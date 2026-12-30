using Newtonsoft.Json.Linq;
using QTP.Common;
using TaskWorker.DeviceEmulation;
using TaskWorker.Models;
using TaskWorker.PlaywrightHumanInput;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace TaskWorker.Browser
{
    internal static class ChromiumArgsBuilder
    {
        private static List<string> InitFPArgs(JToken taskArgs, int maxTouchPoints)
        {
            var result = new List<string>();
            // 结合设备信息（含原始 dev.fingerprint）+ 网络信息（出口 IP / 代理 / 时区 / 运营商 / 城市）
            // 生成稳定种子：同一设备 + 同一网络永远一致，同一设备切换不同 IP 时自动分化，避免跨 IP 指纹撞车
            int deviceSeed = StableSeed.CreateWithNetwork(taskArgs as JObject ?? new JObject());
            uint fingerprint = StableSeed.DeriveFingerprint(deviceSeed);

            /*
            --platform="Android"
            --platform-version="14"
            --full-version="123.0.6261.171"
            --brand="XiaoMiBrowser"
            --brand-version="19.1.40221"
            --product-model="23227RK66C"
            --fingerprint=2113123
            --time-zone=Asia/Shanghai
            --webrtc-ip=62.210.125.97
            --webgl-vendor="Qualcomm"
            --webgl-renderer="Adreno (TM) 610"
            --max-touch-points=5
            --hardware-concurrency=8
            --device-memory=8
            --device-pixel-ratio=2.625
            --screen-size=412,915
            --screen-avail-size=412,915
            --enable-rects-noise
            --enable-image-noise
            --enable-text-noise
            --enable-font-noise
            --enable-audio-noise
            --disable-pdf-viewer
            --touch-emulator-point=0,82
            --netinfo-type=wifi
            --netinfo-effective=4g
            --netinfo-rtt=0
            --enable-battery-charging
            --battery-level=1.0
            --battery-charging-time=0
            --battery-discharging-time=0
            --cookie-enabled
             */

            var rawRenderer = (taskArgs.SelectToken("dev.webgl_renderer")?.Value<string>()
                ?? taskArgs.SelectToken("dev.renderer")?.Value<string>()
                ?? taskArgs.SelectToken("dev.gpu")?.Value<string>()
                ?? string.Empty).Trim();
            var rawVendor = (taskArgs.SelectToken("dev.webgl_vendor")?.Value<string>()
                ?? taskArgs.SelectToken("dev.vendor")?.Value<string>()
                ?? taskArgs.SelectToken("dev.vender")?.Value<string>()
                ?? string.Empty).Trim();

            var os = taskArgs.SelectToken("os")!.Value<int>();
            bool isMobile = os == 1 || os == 2;
            bool isIos = os == 2;

            var useragent = DeviceFingerprintNormalizer.NormalizeAndroidUserAgent(
                taskArgs.SelectToken("dev.ua")?.Value<string>(), isMobile && !isIos);

            result.Add("--devtools-passive");
            result.Add("--deny-permission-prompts");
            result.Add("--hide-bad-flags");
            result.Add("--hide-crashed-bubble");

            if (isIos)
            {
                result.Add("--platform=\"iOS\"");
                result.Add("--screen-color-depth=24");
            }
            else if (os == 7)
            {
                result.Add("--platform=\"Windows\"");
            }
            else
            {
                result.Add("--platform=\"Android\"");
                result.Add("--screen-color-depth=24");
            }
            var make = DeviceFingerprintNormalizer.NormalizeFontMake(taskArgs.SelectToken("dev.make")?.Value<string>());
            if (!isIos && !string.IsNullOrWhiteSpace(make))
            {
                result.Add($"--make=\"{make}\"");
            }

            var rawOsv = (taskArgs.SelectToken("dev.osv")?.Value<string>() ?? "").Trim();
            if (isIos)
            {
                var iosVer = Regex.IsMatch(rawOsv, @"^\d+(\.\d+)*$") ? rawOsv : "17.5";
                result.Add($"--platform-version=\"{iosVer}\"");
            }
            else if (isMobile)
            {
                var androidVer = DeviceFingerprintNormalizer.ResolveAndroidPlatformVersion(rawOsv, useragent);
                result.Add($"--platform-version=\"{androidVer}\"");
            }
            else if (Regex.IsMatch(rawOsv, @"^\d+(\.\d+)*$"))
            {
                result.Add($"--platform-version=\"{rawOsv}\"");
            }

            // --product-model 独立于 brand 传参，确保 UA-CH model 与 WebGL 真机变体匹配不受 brand 影响
            var productModel = taskArgs.SelectToken("dev.model")?.Value<string>()?.Trim() ?? "";
            if (isMobile && !string.IsNullOrWhiteSpace(productModel))
            {
                result.Add(FormatQuotedSwitch("--product-model", productModel));
            }

            var rawBrand = taskArgs.SelectToken("dev.brand")?.Value<string>()?.Trim() ?? "";
            var rawBrandVersion = (taskArgs.SelectToken("dev.brand_version")?.Value<string>()
                ?? taskArgs.SelectToken("dev.brand_full_version")?.Value<string>()
                ?? taskArgs.SelectToken("dev.brandVersion")?.Value<string>()
                ?? "").Trim();
            var (brand, brandVersion) = DeviceFingerprintNormalizer.ResolveUaChBrand(
                rawBrand, rawBrandVersion, useragent, isMobile, isIos);
            if (!string.IsNullOrWhiteSpace(brand))
            {
                result.Add(FormatQuotedSwitch("--brand", brand));
                if (!string.IsNullOrWhiteSpace(brandVersion))
                {
                    result.Add(FormatQuotedSwitch("--brand-version", brandVersion));
                }
            }

            // 时区与语言
            var timeZone = (taskArgs.SelectToken("ipInfo.timezone")?.Value<string>()
                ?? taskArgs.SelectToken("ipInfo.time_zone")?.Value<string>()
                ?? taskArgs.SelectToken("ipInfo.tz")?.Value<string>()
                ?? taskArgs.SelectToken("dev.timezone")?.Value<string>()
                ?? "Asia/Shanghai").Trim();
            if (!string.IsNullOrWhiteSpace(timeZone))
            {
                result.Add($"--time-zone={timeZone}");
            }
            var lang = (taskArgs.SelectToken("dev.lang")?.Value<string>() ?? "zh-CN").Trim();
            if (string.IsNullOrWhiteSpace(lang)) lang = "zh-CN";
            var acceptLang = lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "zh-CN,zh;q=0.9,en-US;q=0.8,en;q=0.7"
                : $"{lang},en-US;q=0.8,en;q=0.7";
            result.Add($"--lang={lang}");
            result.Add(FormatQuotedSwitch("--accept-language", acceptLang));

            result.Add($"--fingerprint={fingerprint}");
            var fingerprintDir = ResolveFingerprintAssetsDir(
                taskArgs.SelectToken("fingerprintDir")?.Value<string>());
            if (!string.IsNullOrWhiteSpace(fingerprintDir))
            {
                result.Add(FormatQuotedSwitch("--fingerprint-dir", fingerprintDir));
            }

            if (isMobile)
            {
                var ipInfoToken = taskArgs.SelectToken("ipInfo") ?? taskArgs.SelectToken("ipinfo");
                result.Add(MobileEnvironmentProfile.BuildNetInfoArgument(
                    deviceSeed,
                    ipInfoToken,
                    timeZone));
                var carrierArg = MobileEnvironmentProfile.BuildCarrierArgument(deviceSeed, ipInfoToken, timeZone);
                if (!string.IsNullOrWhiteSpace(carrierArg))
                {
                    result.Add(carrierArg);
                }
            }

            // 始终禁止非代理 UDP，防止 WebRTC 泄露本机真实 IP
            result.Add("--webrtc-ip-handling-policy=disable_non_proxied_udp");
            var realIp = taskArgs.SelectToken("realIp")?.Value<string>()
                ?? taskArgs.SelectToken("ipInfo.ip")?.Value<string>()
                ?? taskArgs.SelectToken("ipInfo.query")?.Value<string>();
            if (!string.IsNullOrWhiteSpace(realIp))
            {
                result.Add($"--webrtc-ip={realIp.Trim()}");
            }

            // 规范化厂商与 GPU 命名（IMG->Imagination Technologies, HiSilicon/Maleoon->HUAWEI, Adreno 710->Adreno (TM) 710）；
            // 为空时交给 chromium135_v2 自动匹配平台/厂商内置档案
            var (vendor, renderer) = DeviceFingerprintNormalizer.NormalizeWebGl(
                rawVendor, rawRenderer, brand, useragent, isIos);
            if (!string.IsNullOrWhiteSpace(renderer))
            {
                if (!string.IsNullOrWhiteSpace(vendor))
                    result.Add(FormatQuotedSwitch("--webgl-vendor", vendor));
                result.Add(FormatQuotedSwitch("--webgl-renderer", renderer));
            }

            // 自动化测试模式：保持自动授权定位（避免人工点击 prompt），并按设备+IP 种子随机化真实 GPS 定位精度（12~48m）
            if (taskArgs.SelectToken("ipInfo.lat") != null &&
                taskArgs.SelectToken("ipInfo.lon") != null &&
                double.TryParse(taskArgs.SelectToken("ipInfo.lat")!.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var geoLat) &&
                double.TryParse(taskArgs.SelectToken("ipInfo.lon")!.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var geoLon) &&
                double.IsFinite(geoLat) && double.IsFinite(geoLon))
            {
                var geoRng = StableSeed.CreateRandom(deviceSeed, "geo-acc");
                int accuracyMeters = geoRng.Next(12, 49);
                result.Add(string.Create(CultureInfo.InvariantCulture, $"--geolocation={geoLat:F6},{geoLon:F6},{accuracyMeters}"));
                result.Add("--allow-permissions=geolocation");
            }

            var cpuText = taskArgs.SelectToken("dev.cpu")?.ToString();
            var cpu = int.TryParse(cpuText, out var parsedCpu) && parsedCpu > 0 ? parsedCpu : 8;
            result.Add($"--hardware-concurrency={cpu}");

            var ram = (taskArgs.SelectToken("dev.ram")?.ToString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var validRam = ram.Select(x => int.TryParse(x, out var value) ? value : 0).Where(x => x > 0).ToArray();
            var ramRng = StableSeed.CreateRandom(deviceSeed, "ram");
            int rawRamGb = validRam.Length == 0 ? 8 : validRam[ramRng.Next(0, validRam.Length)];
            int deviceMemory = NormalizeDeviceMemory(rawRamGb);
            result.Add($"--device-memory={deviceMemory}");

            result.Add(BuildJsMemoryInfoArgument(deviceMemory, deviceSeed));
            if (os == 1 || os == 2)
            {
                result.Add($"--max-touch-points={maxTouchPoints}");
            }

            var storageText = taskArgs.SelectToken("dev.storage")?.ToString();
            var storageGb = long.TryParse(storageText, out var parsedStorage) && parsedStorage > 0 && parsedStorage <= long.MaxValue / (1024L * 1024 * 1024) ? parsedStorage : 128;
            var storage = storageGb * 1024L * 1024 * 1024;
            var storageRng = StableSeed.CreateRandom(deviceSeed, "storage");
            long availableQuota = (long)Math.Ceiling(storage * (storageRng.Next(35, 82) * 0.01));
            // 模拟真机浏览器合理的站点缓存占用（12MB~480MB，远小于配额上限），不再全网固定为 0
            long usedQuota = Math.Min(availableQuota / 20, storageRng.Next(12, 481) * 1024L * 1024L);
            result.Add($"--storage-quota=\"{usedQuota}|{availableQuota}\"");

            result.Add("--enable-canvas-noise");
            result.Add("--enable-audio-noise");
            result.Add("--disable-pdf-viewer");

            if (os == 1 || os == 2)
            {
                result.Add(MobileEnvironmentProfile.BuildBatteryArgument(deviceSeed, timeZone));
            }

            return result;
        }

        /// <summary>
        /// 按 deviceMemory 与会话种子生成合理的 V8 移动端 performance.memory（严格满足 used &lt; total &lt; limit）。
        /// </summary>
        public static string BuildJsMemoryInfoArgument(int deviceMemoryGb, int seed)
        {
            var rng = StableSeed.CreateRandom(seed, "jsmem");
            long limit = deviceMemoryGb switch
            {
                <= 2 => 512L * 1024 * 1024 + rng.Next(0, 64) * 1024L * 1024L,
                4 => 1024L * 1024 * 1024 + rng.Next(32, 160) * 1024L * 1024L,
                _ => 2048L * 1024 * 1024 + rng.Next(64, 256) * 1024L * 1024L
            };
            long used = (rng.Next(140, 420) * 100_000L) + rng.Next(0, 99_999);
            long headroom = (rng.Next(25, 140) * 100_000L) + rng.Next(0, 99_999);
            long total = Math.Min(limit - 1024 * 1024, used + headroom);
            return $"--js-memory-info=\"{used}|{total}|{limit}\"";
        }

        /// <summary>
        /// 解析共享的指纹运行时资产目录（包含 device_fonts / device_font_catalogs / webgl）。
        /// 优先使用显式传入目录，否则默认探测程序运行目录下的 assets 文件夹（如 Build\publish\assets）。
        /// </summary>
        internal static string? ResolveFingerprintAssetsDir(string? explicitOrBaseDir = null, bool treatAsBaseDirectory = false)
        {
            string? candidate = null;
            if (!string.IsNullOrWhiteSpace(explicitOrBaseDir))
            {
                candidate = treatAsBaseDirectory
                    ? Path.Combine(explicitOrBaseDir, "assets")
                    : explicitOrBaseDir;
            }
            else if (!string.IsNullOrWhiteSpace(AppDomain.CurrentDomain.BaseDirectory))
            {
                candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets");
            }

            if (string.IsNullOrWhiteSpace(candidate))
                return null;

            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            if (!Directory.Exists(fullPath))
                return null;

            if (Directory.Exists(Path.Combine(fullPath, "device_fonts")) ||
                Directory.Exists(Path.Combine(fullPath, "device_font_catalogs")) ||
                Directory.Exists(Path.Combine(fullPath, "webgl")))
            {
                return fullPath;
            }

            return null;
        }

        public static string FormatQuotedSwitch(string switchName, string value)
        {
            var sanitized = (value ?? string.Empty)
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("\"", "\\\"");
            return $"{switchName}=\"{sanitized}\"";
        }

        /// <summary>
        /// 真实 Chrome navigator.deviceMemory 仅返回 2 的幂档位（1 / 2 / 4 / 8 GB，上限 8），
        /// 向下对齐防止出现 6GB / 12GB 等非规范值暴露模拟特征。
        /// </summary>
        internal static int NormalizeDeviceMemory(int rawRamGb)
        {
            if (rawRamGb <= 0) return 8;
            if (rawRamGb >= 8) return 8;
            if (rawRamGb >= 4) return 4;
            if (rawRamGb >= 2) return 2;
            return 1;
        }
        internal static List<string> Build(TaskConfig config, out string proxyServer)
        {
            var display = config.DisplayProfile ??= DeviceDisplayProfile.From(config);

            var args = new List<string>
            {
                "--disable-field-trial-config",
                "--disable-background-networking",
                "--disable-background-timer-throttling",
                "--disable-backgrounding-occluded-windows",
                "--disable-breakpad",
                "--no-default-browser-check",
                "--disable-dev-shm-usage",
                "--disable-features=AvoidUnnecessaryBeforeUnloadCheckSync,BoundaryEventDispatchTracksNodeRemoval,DestroyProfileOnBrowserClose,DialMediaRouteProvider,GlobalMediaControls,HttpsUpgrades,HttpsFirstBalancedMode,HttpsFirstBalancedModeAutoEnable,HttpsFirstModeIncognito,HttpsFirstModeV2ForEngagedSites,HttpsFirstModeV2ForTypicallySecureUsers,HttpsOnlyModeForAdvancedProtectionUsers,LensOverlay,MediaRouter,PaintHolding,ThirdPartyStoragePartitioning,Translate,AutoDeElevate,RenderDocument,OptimizationHints,DnsOverHttps,UseDnsHttpsSvcbAlpn",
                "--disable-hang-monitor",
                "--disable-prompt-on-repost",
                "--disable-renderer-backgrounding",
                "--no-first-run",
                "--password-store=basic",
                "--use-mock-keychain",
                "--no-service-autorun",
                "--force-prefers-no-reduced-motion",
                "--virtual-clipboard",
                "--window-position=0,0",
                $"--device-pixel-ratio={display.DprArgument}",
                $"--screen-size={display.ScreenWidth},{display.ScreenHeight}",
                "--screen-color-depth=24",
            };

            var normalizedUa = DeviceFingerprintNormalizer.NormalizeAndroidUserAgent(config.UserAgent, display.Mobile && config.Os == 1);
            if (!string.IsNullOrWhiteSpace(normalizedUa))
            {
                args.Add(FormatQuotedSwitch("--user-agent", normalizedUa));
            }

            if (display.Mobile)
            {
                args.Add("--touch-events=enabled");
                args.Add($"--status-bar-height={display.StatusBarHeight}");
                args.Add($"--address-bar-height={display.AddressBarHeight}");
                args.Add($"--bottom-bar-height={display.BottomBarHeight}");
                args.Add($"--nav-bar-height={display.NavBarHeight}");
                args.Add("--mobile-autohide-toolbar");
                if (display.HasExplicitAvailableSize)
                {
                    args.Add($"--screen-avail-size={display.AvailableWidth},{display.AvailableHeight}");
                }
            }
            else
            {
                args.Add($"--window-size={display.WindowWidth},{display.WindowHeight}");
                args.Add($"--screen-avail-size={display.AvailableWidth},{display.AvailableHeight}");
            }

            proxyServer = string.Empty;
            var isProxyMode = config.TaskArgs.SelectToken("isProxyMode")?.Value<bool>() ?? false;
            if (isProxyMode)
            {
                proxyServer = config.TaskArgs.SelectToken("proxy_server")!.Value<string>() ?? string.Empty;
                var protocol = config.TaskArgs.SelectToken("protocol")?.Value<string>();
                var endpoint = ProxyFailureClassifier.Address(proxyServer, protocol);
                args.Add(FormatQuotedSwitch("--proxy-server", endpoint));
                if (Uri.TryCreate(endpoint, UriKind.Absolute, out var proxyUri))
                {
                    // --proxy-strict 会禁止本地 DNS 解析以封堵所有旁路泄漏，仅在代理端点为 IP 字面量时启用
                    if (!string.IsNullOrWhiteSpace(proxyUri.DnsSafeHost) &&
                        IPAddress.TryParse(proxyUri.DnsSafeHost, out _))
                    {
                        args.Add("--proxy-strict");
                    }
                    if (string.Equals(proxyUri.Scheme, "socks5", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(proxyUri.Host))
                            args.Add(FormatQuotedSwitch("--host-resolver-rules", $"MAP * ~NOTFOUND , EXCLUDE {proxyUri.Host}"));
                        args.Add("--proxy-bypass-list=<-loopback>");
                    }
                }
            }

            if (config.TaskArgs.SelectToken("isHiddenMode")?.Value<bool>() ?? false)
                args.Add("--headless");

            if (config.TaskArgs.SelectToken("incognito")?.Value<bool>() ?? false)
            {
                args.Add("--incognito");
                args.Add("--enable-incognito-themes");
            }

            args.AddRange(InitFPArgs(config.TaskArgs, config.MaxTouchPoints));
            return args.Distinct().ToList();
        }
    }
}
