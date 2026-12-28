using System.Text.RegularExpressions;

namespace TaskWorker
{
    /// <summary>
    /// 针对真实安卓设备指纹库（如 设备指纹_合并_全量.jsonl / fingerprint.php）做真机一致性规范化：
    /// 1) 严格保留设备库 UA 中的 Chrome/EdgA 版本号，不做钳制；
    /// 2) osv 与 UA 内声明的 Android 主版本对齐（保留缩减 UA Android 10; K 的高熵 osv）；
    /// 3) UA-CH brand 映射对齐真机：国产壳/WebView 统一使用 Android WebView（不传 --brand-version），
    ///    仅 Google Chrome / Microsoft Edge 传自身品牌，避免在 Sec-CH-UA 中伪造 XiaoMiBrowser: 21 等假品牌；
    /// 4) WebGL vendor/gpu 规范化：IMG->Imagination Technologies, HiSilicon/Maleoon->HUAWEI, Adreno 710->Adreno (TM) 710；
    /// 5) 字体目录 make 规范化：redmi/poco->xiaomi, oneplus/realme->oppo, iqoo->vivo。
    /// </summary>
    public static class DeviceFingerprintNormalizer
    {
        private static readonly Regex RxAndroidVersion = new(@"Android\s+(\d+(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RxReducedAndroidUa = new(@"Android\s+10;\s*K\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RxBareAdreno = new(@"^Adreno\s+(?!\(TM\))(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RxBarePowerVr = new(@"^(?:BXM|GE|GM|GT|GX|IMG\s*BXM|Rogue)[-\s]?\w+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string NormalizeAndroidUserAgent(string? ua, bool isMobile)
        {
            // 严格按设备库原始 Chrome 版本透传，不做版本钳制
            return (ua ?? string.Empty).Trim();
        }

        public static string ResolveAndroidPlatformVersion(string? rawOsv, string? userAgent)
        {
            string ua = userAgent ?? string.Empty;
            string candidate = string.Empty;

            // 非缩减 UA（Android 10; K）时，优先以 UA 内声明的 Android 版本为准，防止 osv 与 UA 自相矛盾
            if (!string.IsNullOrWhiteSpace(ua) && !RxReducedAndroidUa.IsMatch(ua))
            {
                var m = RxAndroidVersion.Match(ua);
                if (m.Success)
                    candidate = m.Groups[1].Value.Trim();
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                string trimmedOsv = (rawOsv ?? string.Empty).Trim();
                if (Regex.IsMatch(trimmedOsv, @"^\d+(\.\d+)*$"))
                    candidate = trimmedOsv;
            }

            if (string.IsNullOrWhiteSpace(candidate))
                candidate = "14.0.0";
            else if (!candidate.Contains('.'))
                candidate += ".0.0";
            else if (candidate.Count(c => c == '.') == 1)
                candidate += ".0";

            return candidate;
        }

        /// <summary>
        /// 解析真机一致的 UA-CH brand。
        /// 国产手机自带浏览器与 App 壳在真机 Sec-CH-UA / navigator.userAgentData.brands 中统一表现为
        /// Android WebView + Chromium（不写入壳品牌名和壳版本号）。
        /// </summary>
        public static (string Brand, string BrandVersion) ResolveUaChBrand(
            string? rawBrand,
            string? rawBrandVersion,
            string? userAgent,
            bool isMobile,
            bool isIos)
        {
            if (isIos)
                return (string.Empty, string.Empty);

            string b = (rawBrand ?? string.Empty).Trim();
            string ua = userAgent ?? string.Empty;

            if (b.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("Edge", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("EdgA/", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase))
            {
                return ("Microsoft Edge", string.Empty);
            }

            // 识别国产壳 / App 内置 WebView 浏览器：真机 UA-CH 为 Android WebView，不塞假壳品牌与壳版本
            bool isDomesticShellOrWebView =
                ua.Contains("; wv)", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("Version/4.0", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("MiuiBrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("HeyTapBrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("VivoBrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("HuaweiBrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("bdhonorbrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("HonorBrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("UCBrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("Quark/", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("MQQBrowser", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("baiduboxapp", StringComparison.OrdinalIgnoreCase) ||
                ua.Contains("SogouMSE", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("Android WebView", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("XiaoMiBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("HeyTapBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("OPPOBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("VivoBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("HuaweiBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("HonorBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("HONORBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("UCBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("Quark", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("QQBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("MQQBrowser", StringComparison.OrdinalIgnoreCase) ||
                b.Contains("baiduboxapp", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("SogouMSE", StringComparison.OrdinalIgnoreCase);

            if (isMobile && isDomesticShellOrWebView)
            {
                return ("Android WebView", string.Empty);
            }

            if (b.Equals("Google Chrome", StringComparison.OrdinalIgnoreCase) ||
                b.Equals("Chrome", StringComparison.OrdinalIgnoreCase))
            {
                return ("Google Chrome", string.Empty);
            }

            // 其他海外独立浏览器（如 Opera / Samsung Internet）保留显式品牌与版本
            if (!string.IsNullOrWhiteSpace(b))
            {
                return (b, (rawBrandVersion ?? string.Empty).Trim());
            }

            if (isMobile && ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase))
            {
                return ("Google Chrome", string.Empty);
            }

            return (string.Empty, string.Empty);
        }

        public static string NormalizeFontMake(string? rawMake)
        {
            string make = (rawMake ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(make))
                return string.Empty;

            if (make is "redmi" or "poco" or "blackshark")
                return "xiaomi";
            if (make is "oneplus" or "realme")
                return "oppo";
            if (make is "iqoo")
                return "vivo";
            return make;
        }

        public static (string Vendor, string Renderer) NormalizeWebGl(
            string? rawVendor,
            string? rawRenderer,
            string resolvedBrand,
            string? userAgent,
            bool isIos)
        {
            string vendor = (rawVendor ?? string.Empty).Trim();
            string renderer = (rawRenderer ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(renderer))
                return (string.Empty, string.Empty);

            if (isIos)
            {
                if (string.IsNullOrWhiteSpace(vendor)) vendor = "Apple Inc.";
                return (vendor, renderer);
            }

            bool alreadyAngle = renderer.StartsWith("ANGLE", StringComparison.OrdinalIgnoreCase);
            if (!alreadyAngle)
            {
                // 规范化厂商名：IMG -> Imagination Technologies, HiSilicon/Maleoon -> HUAWEI
                if (vendor.Equals("IMG", StringComparison.OrdinalIgnoreCase))
                    vendor = "Imagination Technologies";
                else if (vendor.Equals("HiSilicon", StringComparison.OrdinalIgnoreCase) ||
                         vendor.Equals("Maleoon", StringComparison.OrdinalIgnoreCase) ||
                         vendor.Equals("Huawei", StringComparison.OrdinalIgnoreCase))
                    vendor = "HUAWEI";

                // 规范化高通裸名：Adreno 710 -> Adreno (TM) 710（对齐 webgl/index.json 与真机）
                if (RxBareAdreno.IsMatch(renderer))
                {
                    renderer = RxBareAdreno.Replace(renderer, "Adreno (TM) $1");
                    if (string.IsNullOrWhiteSpace(vendor))
                        vendor = "Qualcomm";
                }
                else if (vendor.Equals("Imagination Technologies", StringComparison.OrdinalIgnoreCase) &&
                         !renderer.StartsWith("PowerVR", StringComparison.OrdinalIgnoreCase) &&
                         RxBarePowerVr.IsMatch(renderer))
                {
                    renderer = "PowerVR " + renderer;
                }

                // 仅 Google Chrome / Microsoft Edge 包装成 ANGLE 格式；Android WebView 与国产壳保持真机原生 WebGL 命名
                bool useAngleWrapper =
                    resolvedBrand.Equals("Google Chrome", StringComparison.OrdinalIgnoreCase) ||
                    resolvedBrand.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase) ||
                    (userAgent ?? string.Empty).Contains("Edg", StringComparison.OrdinalIgnoreCase);

                if (useAngleWrapper && !string.IsNullOrWhiteSpace(vendor))
                {
                    return ($"Google Inc. ({vendor})", $"ANGLE ({vendor}, {renderer}, OpenGL ES 3.2)");
                }
            }

            return (vendor, renderer);
        }
    }
}
