using System.Globalization;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using QTP.Common;
using TaskWorker.DeviceEmulation;
using TaskWorker.Models;

int checks = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
TaskConfig Config(string json = "{}", string ua = "Android Chrome Mobile") => new()
{ Sw = 412, Sh = 915, DeviceScale = 2.625f, Os = 1, TaskArgs = JObject.Parse(json), UserAgent = ua };
var profile = DeviceDisplayProfile.From(Config());
Check(profile.AvailableHeight == 859 && profile.ViewportHeight == 759, "默认可用区域和网页视口分别扣除四栏高度（36+52+48+20）");
Check(DeviceDisplayProfile.From(Config(ua: "Android; wv) Chrome Mobile")).ViewportHeight == 759, "当前 WebView 默认使用相同的栏位配置");
var explicitProfile = DeviceDisplayProfile.From(Config("{dev:{availHeight:867,viewportHeight:800,windowWidth:640,windowHeight:1040}}"));
Check(explicitProfile.AvailableHeight == 867 && explicitProfile.ViewportHeight == 800 && explicitProfile.WindowWidth == 640, "支持明确覆盖屏幕可用区域、视口及 Windows 窗口尺寸");
var oldCulture = CultureInfo.CurrentCulture;
try { CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE"); Check(profile.DprArgument == "2.625", "DPR 启动参数不受区域小数格式影响"); }
finally { CultureInfo.CurrentCulture = oldCulture; }
try { DeviceDisplayProfile.From(Config("{dev:{viewportHeight:0}}")); throw new Exception("Accepted invalid size"); }
catch (ArgumentOutOfRangeException) { Check(true, "非法视口尺寸在启动前拒绝"); }
using (var cancel = new CancellationTokenSource())
{
    var worker = new TaskWorker.TaskWorkerService(null!, null!, null!, null!, null!, new QTP.Common.Infrastructure.AppSettings());
    var build = typeof(TaskWorker.TaskWorkerService).GetMethod("BuildTaskConfig", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var input = JObject.Parse("{os:1,kernelVersion:'135.0.7049.111',cacheName:'display-test',task:{id:1,url:'about:blank'},dev:{sw:1080,sh:2400,ua:'Android Chrome Mobile',make:'Huawei',model:'CTR-L91',ratio:2.44375}}");
    var config = (TaskConfig)build.Invoke(worker, new object[] { "display-test", input, cancel })!;
    var expectedSeed = TaskWorker.PlaywrightHumanInput.StableSeed.CreateWithNetwork(input);
    var expectedMatched = TaskWorker.AndroidViewportMatcher.Match(1080, 2400, "Huawei", "CTR-L91", expectedSeed);
    Check(config.DeviceScale == expectedMatched.DeviceScaleFactor && config.Sw == expectedMatched.CssWidth && config.Sh == expectedMatched.CssHeight &&
        Math.Abs(config.DeviceScale - 2.44375f) > 0.05f, "忽略接口 dev.ratio，使用 AndroidViewportMatcher 计算的市场合理 DPR");
    input["dev"]!["dpr"] = 3;
    input["dev"]!["model"] = "23117RK66C";
    config = (TaskConfig)build.Invoke(worker, new object[] { "display-test", input, cancel })!;
    Check(config.Sw == 360 && config.Sh == 800 && config.DeviceScale == 3, "明确 DPR 时根据物理分辨率生成 CSS 屏幕尺寸");
    input["dev"]!["cssWidth"] = 400; input["dev"]!["cssHeight"] = 900;
    config = (TaskConfig)build.Invoke(worker, new object[] { "display-test", input, cancel })!;
    Check(config.Sw == 400 && config.Sh == 900, "明确 CSS 屏幕尺寸优先于自动匹配");
    config.DisplayProfile = explicitProfile;
    var buildArgs = typeof(TaskWorker.TaskWorkerService).GetMethod("BuildChromiumArgs", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var parameters = new object?[] { config, null };
    var switches = (List<string>)buildArgs.Invoke(worker, parameters)!;
    Check(switches.Contains("--screen-avail-size=412,867") &&
        switches.Contains("--status-bar-height=36") && switches.Contains("--address-bar-height=52") &&
        switches.Contains("--bottom-bar-height=48") && switches.Contains("--nav-bar-height=20") &&
        switches.Contains("--mobile-autohide-toolbar") && switches.Contains("--devtools-passive") &&
        switches.Contains("--product-model=\"23117RK66C\"") &&
        switches.Contains("--device-pixel-ratio=2.625") &&
        !switches.Contains("--disable-gpu") && !switches.Contains("--force-color-profile=srgb"),
        "启动参数使用 chromium135_v2 四栏配置、独立 DPR、被动 CDP 且不强开软件渲染");
    Check(switches.Contains("--hardware-concurrency=8") && switches.Contains("--device-memory=8") &&
        switches.Any(x => x.StartsWith("--storage-quota=", StringComparison.Ordinal)),
        "缺失 CPU、内存和存储时仍能生成启动参数");
    input["dev"]!["cpu"] = 0; input["dev"]!["storage"] = JValue.CreateNull();
    switches = (List<string>)buildArgs.Invoke(worker, new object?[] { config, null })!;
    Check(switches.Contains("--hardware-concurrency=8") && switches.Any(x => x.StartsWith("--storage-quota=", StringComparison.Ordinal)),
        "CPU 为零及存储为 JSON null 时仍使用默认值");

    // 验证 deviceMemory 严格量化到真机 Chrome 2 的幂档位（6->4, 12->8, 3->2, 1->1）
    foreach (var (ramVal, expectedMem) in new[] { ("6", 4), ("12", 8), ("16", 8), ("3", 2), ("1", 1), ("4", 4), ("8", 8) })
    {
        input["dev"]!["ram"] = ramVal;
        var memSwitches = (List<string>)buildArgs.Invoke(worker, new object?[] { config, null })!;
        Check(memSwitches.Contains($"--device-memory={expectedMem}"), $"ram={ramVal} 规范化为 --device-memory={expectedMem}");
    }

    // 验证同一设备 + 同一网络多次构建启动参数完全一致，切换不同 IP 时即使 dev.fingerprint 相同也会自动分化
    input["dev"]!["ram"] = "6,8";
    input["dev"]!["storage"] = "256";
    input["dev"]!["fingerprint"] = 1388663;
    input["realIp"] = "118.248.225.244";
    input["ipInfo"] = JObject.Parse("{ip:'118.248.225.244',timezone:'Asia/Shanghai',isp:'China Telecom',city:'Shanghai'}");
    var firstRun = (List<string>)buildArgs.Invoke(worker, new object?[] { config, null })!;
    var secondRun = (List<string>)buildArgs.Invoke(worker, new object?[] { config, null })!;
    Check(firstRun.SequenceEqual(secondRun), "同一设备+同一网络多次构建的启动参数完全稳定一致");

    var fpIpA = firstRun.First(x => x.StartsWith("--fingerprint=", StringComparison.Ordinal));
    input["realIp"] = "202.96.128.86";
    input["ipInfo"] = JObject.Parse("{ip:'202.96.128.86',timezone:'Asia/Shanghai',isp:'China Unicom',city:'Guangzhou'}");
    var otherIpRun = (List<string>)buildArgs.Invoke(worker, new object?[] { config, null })!;
    var fpIpB = otherIpRun.First(x => x.StartsWith("--fingerprint=", StringComparison.Ordinal));
    Check(fpIpA != fpIpB && fpIpA != "--fingerprint=1388663" && fpIpB != "--fingerprint=1388663",
        "同一设备（含相同 dev.fingerprint）在不同 IP 下自动派生不同指纹种子，避免跨 IP 撞车");

    input["realIp"] = "118.248.225.244";
    input["ipInfo"] = JObject.Parse("{ip:'118.248.225.244',timezone:'Asia/Shanghai',isp:'China Telecom',city:'Shanghai'}");
    var backToIpARun = (List<string>)buildArgs.Invoke(worker, new object?[] { config, null })!;
    Check(backToIpARun.SequenceEqual(firstRun), "切回原 IP 后指纹种子与全部派生参数精确复现");

    // 验证禁用 HTTPS-First 拦截页特性
    var disableFeat = firstRun.FirstOrDefault(x => x.StartsWith("--disable-features=", StringComparison.Ordinal)) ?? "";
    Check(disableFeat.Contains("HttpsFirstBalancedMode") && disableFeat.Contains("HttpsFirstModeIncognito") && disableFeat.Contains("HttpsUpgrades"),
        "禁用 HTTPS-First 拦截页避免打开 HTTP 链接弹出不支持安全连接提示");

    // 验证网络参数符合 Chrome Blink 量化规范（rtt 为 25/50ms 整数倍，downlink 为 0.05 步进且 <= 10.0）
    var netArg = firstRun.First(x => x.StartsWith("--netinfo=", StringComparison.Ordinal));
    var netParts = netArg["--netinfo=".Length..].Split(',');
    int parsedRtt = int.Parse(netParts[2], CultureInfo.InvariantCulture);
    double parsedDownlink = double.Parse(netParts[3], CultureInfo.InvariantCulture);
    Check(netParts[0] == "4g" && (netParts[1] is "wifi" or "cellular") &&
        parsedRtt >= 50 && parsedRtt <= 150 && parsedRtt % 25 == 0 &&
        parsedDownlink >= 2.5 && parsedDownlink <= 10.0 &&
        Math.Abs(Math.Round(parsedDownlink * 20.0) - parsedDownlink * 20.0) < 1e-6,
        "网络参数按 Wi-Fi/4G 分档并严格符合 Chrome rtt/downlink 量化规范");

    // 验证电量昼夜时段分布（上午高电低充电率 vs 夜间高充电率）与物理一致性
    var morningUtc = new DateTime(2026, 12, 27, 1, 15, 0, DateTimeKind.Utc); // 09:15 Asia/Shanghai
    var nightUtc = new DateTime(2026, 12, 27, 15, 15, 0, DateTimeKind.Utc);   // 23:15 Asia/Shanghai
    int morningCharge = 0, nightCharge = 0;
    double morningDischargeSum = 0; int morningDischargeCount = 0;
    for (int seed = 1000; seed < 1100; seed++)
    {
        var mBat = TaskWorker.MobileEnvironmentProfile.BuildBatteryArgument(seed, "Asia/Shanghai", morningUtc)["--battery=".Length..].Split(',');
        var nBat = TaskWorker.MobileEnvironmentProfile.BuildBatteryArgument(seed, "Asia/Shanghai", nightUtc)["--battery=".Length..].Split(',');
        double mLvl = double.Parse(mBat[3], CultureInfo.InvariantCulture);
        if (mBat[0] == "1") morningCharge++;
        else { morningDischargeSum += mLvl; morningDischargeCount++; }
        if (nBat[0] == "1") nightCharge++;
    }
    Check(nightCharge > morningCharge && (morningDischargeSum / morningDischargeCount) >= 0.72,
        "电量昼夜模型符合真机作息（上午高电低充，夜间高充电率）");

    // 验证运营商名称映射（电信/联通/移动 -> --carrier）
    Check(firstRun.Contains("--carrier=\"中国电信\"") && otherIpRun.Contains("--carrier=\"中国联通\""),
        "IP 运营商自动映射为顶部状态栏 --carrier（中国电信 / 中国联通）");
    Check(TaskWorker.MobileEnvironmentProfile.ResolveCarrierName(1, JObject.Parse("{isp:'中国移动'}"), "Asia/Shanghai") == "中国移动" &&
        TaskWorker.MobileEnvironmentProfile.ResolveCarrierName(1, JObject.Parse("{isp:'China Mobile Communications'}"), "Asia/Shanghai") == "中国移动" &&
        TaskWorker.MobileEnvironmentProfile.ResolveCarrierName(1, JObject.Parse("{isp:'联通'}"), "Asia/Shanghai") == "中国联通" &&
        TaskWorker.MobileEnvironmentProfile.ResolveCarrierName(1, JObject.Parse("{isp:'电信'}"), "Asia/Shanghai") == "中国电信",
        "支持中英文运营商名称标准化映射（移动/联通/电信）");

    // 验证真实指纹库样本规范化：国产壳 -> Android WebView（不塞假 --brand-version）、osv 对齐 UA、Adreno 补 (TM)、IMG/HiSilicon 规范化、Chrome>135 钳制
    var redmiTask = JObject.Parse(@"{
        os: 1, kernelVersion: '135.0.7049.111', cacheName: 'redmi-norm',
        realIp: '118.248.225.244', ipInfo: { ip: '118.248.225.244', timezone: 'Asia/Shanghai', isp: 'China Mobile' },
        task: { id: 2, url: 'about:blank' },
        dev: {
            name: 'Redmi Note 17 Pro New Edition', make: 'Xiaomi', model: '2607DRA18G',
            sw: 1280, sh: 2772, osv: '14', vendor: 'Qualcomm', gpu: 'Adreno 710', cpu: 8, ram: 8, storage: 256,
            brand: 'XiaoMiBrowser', brand_version: '21.0.1061111',
            ua: 'Mozilla/5.0 (Linux; U; Android 16; zh-cn; 2607DRA18G Build/BP2A.250605.031.A3) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/135.0.7049.79 Mobile Safari/537.36 XiaoMi/MiuiBrowser/21.0.1061111'
        }
    }");
    var redmiCfg = (TaskConfig)build.Invoke(worker, new object[] { "redmi-norm", redmiTask, cancel })!;
    var redmiArgs = (List<string>)buildArgs.Invoke(worker, new object?[] { redmiCfg, null })!;
    Check(redmiArgs.Contains("--brand=\"Android WebView\"") &&
        !redmiArgs.Any(x => x.StartsWith("--brand-version=", StringComparison.Ordinal)) &&
        redmiArgs.Contains("--platform-version=\"16.0.0\"") &&
        redmiArgs.Contains("--webgl-vendor=\"Qualcomm\"") &&
        redmiArgs.Contains("--webgl-renderer=\"Adreno (TM) 710\"") &&
        redmiArgs.Contains("--carrier=\"中国移动\""),
        "国产壳浏览器按真机映射为 Android WebView（无假 brand-version），同步对齐 osv=16 与 Adreno (TM) 710");

    var futureUa = TaskWorker.DeviceFingerprintNormalizer.NormalizeAndroidUserAgent(
        "Mozilla/5.0 (Linux; Android 15; X) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.7559.10 Mobile Safari/537.36", true);
    var (imgV, imgR) = TaskWorker.DeviceFingerprintNormalizer.NormalizeWebGl("IMG", "BXM-8-256", "Android WebView", "", false);
    var (hwV, hwR) = TaskWorker.DeviceFingerprintNormalizer.NormalizeWebGl("Maleoon", "Maleoon 910", "Android WebView", "", false);
    Check(futureUa.Contains("Chrome/144.0.7559.10") &&
        imgV == "Imagination Technologies" && imgR == "PowerVR BXM-8-256" &&
        hwV == "HUAWEI" && hwR == "Maleoon 910",
        "严格保留设备库原始 Chrome 版本不钳制，IMG/Maleoon 厂商名自动规范化");

    // 验证 1.5K 与细长外屏边界修复 + 75/25 显示大小分布
    var slimTall = TaskWorker.AndroidViewportMatcher.Match(1080, 2832, "Huawei", "VDE-AL00", 12345);
    var k15a = TaskWorker.AndroidViewportMatcher.Match(1220, 2712, "Xiaomi", "2311DRK48C", 12345);
    var k15b = TaskWorker.AndroidViewportMatcher.Match(1216, 2640, "Oppo", "PKB110", 12345);
    Check(!slimTall.IsFallback && !slimTall.IsSuspiciousInput && slimTall.CssWidth >= 355 && slimTall.CssWidth <= 415 &&
        k15a.CssWidth >= 355 && k15a.CssWidth <= 415 && k15b.CssWidth >= 355 && k15b.CssWidth <= 415,
        "1080x2832 细长外屏与 1216/1220 1.5K 屏无回退且 CSS 宽严格在 355~415px");

    var factoryDpr = TaskWorker.AndroidViewportMatcher.Match(1280, 2772, "Xiaomi", "2607DRA18G").DeviceScaleFactor;
    int sameAsFactory = 0, altDpr = 0;
    for (int s = 1; s <= 200; s++)
    {
        var r = TaskWorker.AndroidViewportMatcher.Match(1280, 2772, "Xiaomi", "2607DRA18G", s * 7919);
        if (Math.Abs(r.DeviceScaleFactor - factoryDpr) < 0.001f) sameAsFactory++;
        else altDpr++;
    }
    Check(sameAsFactory >= 120 && sameAsFactory <= 180 && altDpr >= 20,
        $"同型号在不同用户种子下自然呈现 75/25 显示大小分布（默认={sameAsFactory}/200，相邻档位={altDpr}/200）");

    // 动态 js_memory_info 与命令行转义验证
    var jsMemA = TaskWorker.TaskWorkerService.BuildJsMemoryInfoArgument(4, 1001);
    var jsMemB = TaskWorker.TaskWorkerService.BuildJsMemoryInfoArgument(8, 2002);
    var partsA = jsMemA.Split('"')[1].Split('|').Select(long.Parse).ToArray();
    var partsB = jsMemB.Split('"')[1].Split('|').Select(long.Parse).ToArray();
    Check(jsMemA != jsMemB && partsA[0] < partsA[1] && partsA[1] < partsA[2] && partsB[2] > partsA[2],
        "js_memory_info 按内存档位与种子动态生成且严格满足 used < total < limit");

    var escaped = TaskWorker.TaskWorkerService.FormatQuotedSwitch("--webgl-renderer", "ANGLE (\"Adreno\")\n750");
    Check(escaped == "--webgl-renderer=\"ANGLE (\\\"Adreno\\\") 750\"",
        "命令行引号参数安全转义双引号与换行符");

    // 共享指纹资产目录（assets）解析与 --fingerprint-dir 启动参数验证
    var tempAssetsRoot = Path.Combine(Path.GetTempPath(), "smauto-fp-assets-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(tempAssetsRoot);
        Check(TaskWorker.TaskWorkerService.ResolveFingerprintAssetsDir(tempAssetsRoot) == null,
            "缺少 assets 目录时不输出 --fingerprint-dir");
        var tempAssetsDir = Path.Combine(tempAssetsRoot, "assets");
        Directory.CreateDirectory(tempAssetsDir);
        Check(TaskWorker.TaskWorkerService.ResolveFingerprintAssetsDir(tempAssetsRoot) == null,
            "空 assets 目录不误判为有效共享资产目录");
        Directory.CreateDirectory(Path.Combine(tempAssetsDir, "webgl"));
        var resolvedAssets = TaskWorker.TaskWorkerService.ResolveFingerprintAssetsDir(tempAssetsRoot);
        Check(string.Equals(resolvedAssets, tempAssetsDir, StringComparison.OrdinalIgnoreCase),
            "运行目录下存在 assets/webgl 时自动解析共享资产目录");
        input["fingerprintDir"] = tempAssetsDir + Path.DirectorySeparatorChar;
        var fpDirSwitches = (List<string>)buildArgs.Invoke(worker, new object?[] { config, null })!;
        Check(fpDirSwitches.Contains($"--fingerprint-dir=\"{tempAssetsDir}\""),
            "启动参数正确注入 --fingerprint-dir 且去除末尾反斜杠避免引号转义冲突");
        input.Remove("fingerprintDir");
    }
    finally
    {
        if (Directory.Exists(tempAssetsRoot)) Directory.Delete(tempAssetsRoot, recursive: true);
    }

    // HumanTouchP3 真机面板特征验证（MaxTouchPoints=5、显式 0 面积或真实指腹半径、rotationAngle=0）
    var pXiaomi = HumanTouchP3.Input.TouchDeviceProfiles.Resolve("Xiaomi", "23117RK66C");
    var pOppo = HumanTouchP3.Input.TouchDeviceProfiles.Resolve("Oppo", "PEGM10");
    var pVivo = HumanTouchP3.Input.TouchDeviceProfiles.Resolve("Vivo", "V2309A");
    Check(pXiaomi.MaxTouchPoints == 5 && pOppo.MaxTouchPoints == 5 && pVivo.MaxTouchPoints == 5 &&
        !pXiaomi.SupportsRotationAngle && !pOppo.SupportsRotationAngle && !pVivo.SupportsRotationAngle,
        "各品牌触控基线统一 MaxTouchPoints=5 且关闭虚假旋转角");

    var zeroSession = new HumanTouchP3.Input.HumanTouchSession(
        HumanTouchP3.Input.HumanUserProfile.CreateRandom(42),
        new HumanTouchP3.Input.TouchDeviceProfile { ContactStyle = HumanTouchP3.Input.TouchContactStyle.AndroidZeroAreaFixedForce, SupportsTouchArea = false, SupportsRotationAngle = false },
        42);
    var zeroPlan = new HumanTouchP3.Input.GesturePlanner().Plan(zeroSession, 412, 800, new HumanTouchP3.Input.HumanTouchRequest());
    var zeroSamples = new HumanTouchP3.Input.BiomechanicsModel().Apply(zeroSession, zeroPlan, new HumanTouchP3.Input.KinematicsEngine().GenerateBaseTrajectory(zeroSession, zeroPlan));
    Check(zeroSamples.All(s => s.RadiusX == 0 && s.RadiusY == 0 && s.Force == 1.0 && s.RotationAngle == 0),
        "主流安卓零面积模式滑动全程输出 radiusX/Y=0、force=1.0、rotationAngle=0");

    var areaSession = new HumanTouchP3.Input.HumanTouchSession(
        HumanTouchP3.Input.HumanUserProfile.CreateRandom(42),
        new HumanTouchP3.Input.TouchDeviceProfile { ContactStyle = HumanTouchP3.Input.TouchContactStyle.AndroidFingerAreaFixedForce, SupportsTouchArea = true, SupportsRotationAngle = false },
        42);
    var areaPlan = new HumanTouchP3.Input.GesturePlanner().Plan(areaSession, 412, 800, new HumanTouchP3.Input.HumanTouchRequest());
    var areaSamples = new HumanTouchP3.Input.BiomechanicsModel().Apply(areaSession, areaPlan, new HumanTouchP3.Input.KinematicsEngine().GenerateBaseTrajectory(areaSession, areaPlan));
    Check(areaSamples.All(s => s.RadiusX >= 9.5 && s.RadiusX <= 23.0 && s.RadiusY >= 9.5 && s.RadiusY <= 25.0 && s.Force == 1.0 && s.RotationAngle == 0),
        "指腹面积模式输出真实 9.5~25 CSS px 触控半径且 rotationAngle=0");
}
if (args.Length > 0)
{
    if (!args.Contains("--require-native-avail")) explicitProfile = explicitProfile with { AvailableHeight = 915 };
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var token = deadline.Token;
    var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
    string url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
    var fixture = ServeAsync(listener, token);
    var root = Path.Combine(Environment.CurrentDirectory, "tests/DeviceDisplay.RegressionTests/artifacts", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    await using var provider = new PlaywrightProvider();
    await using var processes = new ChromiumSessionManager();
    await using var runtime = new BrowserRuntimeManager(provider, processes, new(1, 1));
    var headed = args.Contains("--headed");
    await using var lease = await runtime.AcquireAsync(new("display", Path.GetFullPath(args[0]), Path.Combine(root, "profile"),
        TimeSpan.FromMinutes(2), $"{(headed ? "" : "--headless=new")} --no-first-run --no-default-browser-check --disable-popup-blocking --window-size=500,1043 " +
        $"--screen-size={explicitProfile.ScreenWidth},{explicitProfile.ScreenHeight} --screen-avail-size={explicitProfile.AvailableWidth},{explicitProfile.AvailableHeight} --force-device-scale-factor=1 --device-pixel-ratio={explicitProfile.DprArgument} about:blank"), token);
    var errors = new List<Exception>();
    await using var controller = await DeviceTargetController.CreateAsync(lease.ProcessSession.CdpEndpoint, explicitProfile, 5,
        ex => { Console.WriteLine("Device target failure: " + ex); lock (errors) errors.Add(ex); }, token);
    await using var sessions = new TaskWorker.CDPSessionManager(lease.Context);
    var page = lease.Context.Pages[0];
    var cdp = await sessions.GetOrCreateSessionAsync(page);
    await controller.WaitForPageAsync(cdp, token);
    var nativeWindow = await DevicePageDisplay.ApplyAsync(cdp, explicitProfile, token);
    Console.WriteLine("Window actual: " + nativeWindow);
    Check(nativeWindow.GetProperty("bounds").GetProperty("width").GetInt32() == 640 &&
        nativeWindow.GetProperty("bounds").GetProperty("height").GetInt32() == 1040, "实际浏览器外部窗口使用独立 DIP 尺寸");
    await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.Load, Timeout = 15000 });
    var reports = new List<object>();
    async Task Inspect(IPage p, string label)
    {
        await p.WaitForFunctionAsync("window.firstMetrics !== undefined", new PageWaitForFunctionOptions { Timeout = 10000 });
        var metrics = await p.EvaluateAsync<JsonElement>("window.firstMetrics");
        Console.WriteLine(label + " actual: " + metrics);
        reports.Add(new { Page = label, FirstScriptMetrics = metrics });
        Check(metrics.GetProperty("sw").GetInt32() == 412 && metrics.GetProperty("sh").GetInt32() == 915 &&
            metrics.GetProperty("aw").GetInt32() == 412 && metrics.GetProperty("ah").GetInt32() == explicitProfile.AvailableHeight &&
            Math.Abs(metrics.GetProperty("dpr").GetDouble() - 2.625) < .001 &&
            Math.Abs(metrics.GetProperty("vw").GetDouble() - 412) < 1 && Math.Abs(metrics.GetProperty("vh").GetDouble() - 800) < 1,
            label + "首个脚本已读取正确的屏幕、可用屏幕、DPR 和网页视口");
    }
    await Inspect(page, "主页面");
    var popup = await page.RunAndWaitForPopupAsync(() => page.EvaluateAsync("url => window.open(url, '_blank')", url + "popup"));
    await popup.WaitForLoadStateAsync(); await Inspect(popup, "弹窗标签页");
    var popupCdp = await sessions.GetOrCreateSessionAsync(popup);
    await controller.WaitForPageAsync(popupCdp, token);
    await DevicePageDisplay.ApplyAsync(popupCdp, explicitProfile, token);
    var newWindow = await page.RunAndWaitForPopupAsync(() => page.EvaluateAsync("url => window.open(url, '_blank', 'width=250,height=300')", url + "window"));
    await newWindow.WaitForLoadStateAsync(); await Inspect(newWindow, "新窗口");
    var newCdp = await sessions.GetOrCreateSessionAsync(newWindow);
    await controller.WaitForPageAsync(newCdp, token);
    var bounds = await DevicePageDisplay.ApplyAsync(newCdp, explicitProfile, token);
    Check(bounds.GetProperty("bounds").GetProperty("width").GetInt32() == 640, "业务指定的小弹窗恢复为任务窗口配置");
    await popup.GotoAsync(url + "redirect"); await Inspect(popup, "同标签页再次导航");
    var blank = await lease.Context.NewPageAsync();
    var blankCdp = await sessions.GetOrCreateSessionAsync(blank);
    await controller.WaitForPageAsync(blankCdp, token); await DevicePageDisplay.ApplyAsync(blankCdp, explicitProfile, token);
    await blank.GotoAsync(url + "newpage"); await Inspect(blank, "主动创建的页面");
    lock (errors) Check(errors.Count == 0, "新页面目标没有初始化错误");
    if (!args.Contains("--require-native-avail"))
    {
        try
        {
            await DevicePageDisplay.ApplyAsync(cdp, explicitProfile with { AvailableHeight = 867 }, token);
            throw new Exception("Native mismatch was accepted");
        }
        catch (InvalidOperationException)
        {
            Check(await page.EvaluateAsync<int>("screen.availHeight") == 915,
                "原生可用屏幕不匹配时拒绝配置，页面属性未被 JS 修改");
        }
    }
    await File.WriteAllTextAsync(Path.Combine(root, "report.json"), JsonSerializer.Serialize(new { Executable = args[0], NativeOnly = true, Headed = headed, Profile = explicitProfile, Reports = reports }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine("REPORT " + Path.Combine(root, "report.json"));
    deadline.Cancel(); listener.Stop(); try { await fixture; } catch (OperationCanceledException) { }
}
Console.WriteLine($"{checks} checks passed.");

static async Task ServeAsync(TcpListener listener, CancellationToken token)
{
    var jobs = new List<Task>();
    try
    {
        while (!token.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(token);
            jobs.Add(ServeClientAsync(client, token));
            jobs.RemoveAll(job => job.IsCompletedSuccessfully);
        }
    }
    finally
    {
        try { await Task.WhenAll(jobs); } catch (OperationCanceledException) { }
    }
}

static async Task ServeClientAsync(TcpClient client, CancellationToken token)
{
    const string html = "<meta name='viewport' content='width=device-width, initial-scale=1'><script>window.firstMetrics={sw:screen.width,sh:screen.height,aw:screen.availWidth,ah:screen.availHeight,dpr:devicePixelRatio,vw:visualViewport.width,vh:visualViewport.height};</script><p>local display fixture</p>";
    using (client)
    {
        using var stream = client.GetStream();
        var buffer = new byte[8192]; if (await stream.ReadAsync(buffer, token) == 0) return;
        var body = Encoding.UTF8.GetBytes(html);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, token); await stream.WriteAsync(body, token);
    }
}
