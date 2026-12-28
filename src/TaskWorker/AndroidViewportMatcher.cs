namespace TaskWorker
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Text;

    public sealed class DeviceProfileResult
    {
        public int PhysicalWidth { get; set; }
        public int PhysicalHeight { get; set; }

        public int CssWidth { get; set; }
        public int CssHeight { get; set; }

        public float DeviceScaleFactor { get; set; }

        public double DprX { get; set; }
        public double DprY { get; set; }

        public double Score { get; set; }

        public bool IsSuspiciousInput { get; set; }
        public bool IsFallback { get; set; }

        public override string ToString()
        {
            return $"Physical={PhysicalWidth}x{PhysicalHeight}, CSS={CssWidth}x{CssHeight}, " +
                   $"DPR={DeviceScaleFactor:F3}, DprX={DprX:F4}, DprY={DprY:F4}, " +
                   $"Score={Score:F6}, Suspicious={IsSuspiciousInput}, Fallback={IsFallback}";
        }
    }

    public static class AndroidViewportMatcher
    {
        /*
         * 真实市场 Android 屏幕 DPR 映射模型：
         *
         * 1. Android 真机 window.devicePixelRatio = ro.sf.lcd_density / 160，
         *    常见系统密度为 20dpi (0.125) 或 40dpi (0.25) 整数档位，
         *    绝不会出现 ppi/160 算出来的非标准小数（如 1.6375 / 2.4625 / 2.73125）。
         * 2. 各主流物理宽度在真实市场的 DPR 分布（兼顾厂商默认 smallestScreenWidthDp）：
         *
         *      < 680        (540p 入门)        -> 1.500 (240dpi, 360dp), 1.750
         *      680 ~ 819    (720p HD+)         -> 2.000 (320dpi, 360dp), 1.875 (300dpi, 384dp), 1.750 (280dpi, 411dp)
         *      820 ~ 999    (828~960p)         -> 2.250 (360dpi), 2.500 (400dpi), 2.000 (320dpi)
         *      1000 ~ 1119  (1080p FHD+)       -> 3.000 (480dpi, 360dp), 2.750 (440dpi, 393dp), 2.625 (420dpi, 411dp)
         *                                         按品牌习惯加权：小米偏 2.75/3.0，华为/荣耀/Vivo/OPPO 偏 3.0/2.75/2.625，
         *                                         三星/Pixel/其他偏 2.625/3.0/2.75
         *      1120 ~ 1149  (1136p 小折叠竖屏)  -> 3.000 (379dp), 2.750 (413dp), 2.625 (433dp)
         *      1150 ~ 1249  (1.5K 1200~1240p)  -> 3.000 (400~413dp), 3.250 (369~382dp), 2.750
         *      1250 ~ 1379  (1.5K 1256~1344p)  -> 3.250 (386~414dp), 3.500 (359~384dp), 3.000 (419~448dp)
         *                                         Vivo 1260p 偏 3.500 (360dp 整除) / 3.250
         *      1380 ~ 1549  (2K 1440p QHD+)    -> 3.500 (560dpi, 411dp), 4.000 (640dpi, 360dp), 3.750 (600dpi, 384dp)
         *      >= 1550      (4K 1644p 索尼等)   -> 4.000 (640dpi, 411dp), 3.750 (600dpi, 438dp)
         *
         * 3. 同一 make + model + 物理分辨率 使用固定 FNV-1a 32-bit 哈希按市场权重稳定抽选，
         *    跨进程/重启完全可复现；直接按 Math.Round(phys / dpr) 计算 CSS 尺寸，不做人为偏移，
         *    确保 DprX ≈ DprY ≈ DeviceScaleFactor。
         */

        private readonly record struct DprOption(float Dpr, int Weight);

        private enum OemFamily
        {
            Generic,
            Xiaomi,
            HuaweiHonor,
            OppoFamily,
            VivoFamily
        }

        private const float MinDpr = 1.500f;
        private const float MaxDpr = 4.000f;

        private const int MinCssWidth = 320;
        private const int MaxCssWidth = 480;

        private const int MinCssHeight = 568;
        private const int MaxCssHeight = 1280;

        private const double MinPhoneRatio = 1.60;
        private const double MaxPhoneRatio = 2.70;

        // 真实 Android 市场存在的标准 lcd_density / 160 档位全集（用于兜底搜索）
        private static readonly float[] StandardMarketDprs =
        {
            1.500f,
            1.750f,
            1.875f,
            2.000f,
            2.250f,
            2.500f,
            2.625f,
            2.750f,
            3.000f,
            3.250f,
            3.375f,
            3.500f,
            3.750f,
            4.000f
        };

        public static DeviceProfileResult Match(
            int width,
            int height,
            string? make,
            string? model)
        {
            return Match(width, height, make, model, sessionSeed: null);
        }

        /// <summary>
        /// 按真实物理分辨率、品牌型号及可选的 sessionSeed（设备+网络稳定种子）匹配市场合理 DPR：
        /// 75% 保持该型号出厂默认系统密度，25% 按 sessionSeed 模拟用户在系统“显示大小”中调过的相邻标准档位；
        /// 同一设备 + 同一网络（相同 sessionSeed）结果 100% 稳定可复现。
        /// </summary>
        public static DeviceProfileResult Match(
            int width,
            int height,
            string? make,
            string? model,
            int? sessionSeed)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "分辨率必须大于 0");

            int physicalWidth = Math.Min(width, height);
            int physicalHeight = Math.Max(width, height);

            double physicalRatio = (double)physicalHeight / physicalWidth;
            bool suspiciousInput = physicalRatio < MinPhoneRatio || physicalRatio > MaxPhoneRatio;

            var oem = ClassifyOem(make);
            var options = GetMarketOptions(physicalWidth, oem);
            int roll = GetStableRoll(make, model, physicalWidth, physicalHeight);
            var orderedDprs = OrderCandidatesByStableWeight(options, roll, sessionSeed, physicalWidth, physicalHeight);

            // 1. 优先按市场权重顺序从当前分辨率档位的真实 DPR 中选取首个合理候选
            for (int i = 0; i < orderedDprs.Length; i++)
            {
                var candidate = TryBuildCandidate(
                    physicalWidth,
                    physicalHeight,
                    orderedDprs[i],
                    suspiciousInput,
                    priorityRank: i);

                if (candidate != null)
                {
                    Debug.WriteLine(
                        $"[AndroidViewportMatcher] make={make}, model={model}, oem={oem}, " +
                        $"roll={roll}, Matched={candidate}");
                    return candidate;
                }
            }

            // 2. 若档位内候选全被边界排除（例如极窄/极宽特殊机），从全量标准 Android DPR 找误差最小者
            if (!suspiciousInput)
            {
                DeviceProfileResult? bestStandard = null;
                foreach (float dpr in StandardMarketDprs)
                {
                    var candidate = TryBuildCandidate(
                        physicalWidth,
                        physicalHeight,
                        dpr,
                        suspiciousInput: false,
                        priorityRank: 0);

                    if (candidate == null)
                        continue;

                    if (bestStandard == null || candidate.Score < bestStandard.Score)
                        bestStandard = candidate;
                }

                if (bestStandard != null)
                {
                    Debug.WriteLine(
                        $"[AndroidViewportMatcher] make={make}, model={model}, " +
                        $"StandardMatched={bestStandard}");
                    return bestStandard;
                }
            }

            // 3. 非竖屏手机比例（如展开态折叠屏/平板）或极端输入：安全回退并标记 IsFallback
            float primaryDpr = options[0].Dpr;
            var fallback = BuildFallback(physicalWidth, physicalHeight, suspiciousInput, primaryDpr);

            Debug.WriteLine(
                $"[AndroidViewportMatcher] make={make}, model={model}, Fallback={fallback}");

            return fallback;
        }

        // 兼容旧调用方式。
        public static DeviceProfileResult Match(int width, int height)
        {
            return Match(width, height, null, null);
        }

        private static OemFamily ClassifyOem(string? make)
        {
            var m = NormalizeKeyPart(make);
            if (string.IsNullOrEmpty(m))
                return OemFamily.Generic;

            if (m.Contains("xiaomi") || m.Contains("redmi") || m.Contains("poco") || m.Contains("blackshark"))
                return OemFamily.Xiaomi;

            if (m.Contains("huawei") || m.Contains("honor"))
                return OemFamily.HuaweiHonor;

            if (m.Contains("oppo") || m.Contains("oneplus") || m.Contains("realme"))
                return OemFamily.OppoFamily;

            if (m.Contains("vivo") || m.Contains("iqoo"))
                return OemFamily.VivoFamily;

            return OemFamily.Generic;
        }

        private static DprOption[] GetMarketOptions(int physicalWidth, OemFamily oem)
        {
            // 540p / 老旧入门机
            if (physicalWidth < 680)
            {
                return new[]
                {
                    new DprOption(1.500f, 85),
                    new DprOption(1.750f, 15)
                };
            }

            // 720p HD+（720x1600 / 720x1604 / 720x1612 / 720x1520）
            if (physicalWidth < 820)
            {
                return new[]
                {
                    new DprOption(2.000f, 75), // 360dp 主流
                    new DprOption(1.875f, 15), // 384dp
                    new DprOption(1.750f, 10)  // 411dp
                };
            }

            // 828 ~ 999px
            if (physicalWidth < 1000)
            {
                return new[]
                {
                    new DprOption(2.250f, 55),
                    new DprOption(2.500f, 30),
                    new DprOption(2.000f, 15)
                };
            }

            // 1080p FHD+（1080x2400 / 1080x2412 / 1080x2388 / 1080x2340 / 1080x2460）
            if (physicalWidth < 1120)
            {
                return oem switch
                {
                    // 小米/红米 MIUI & HyperOS 默认 440dpi(2.75->393dp) 与 480dpi(3.0->360dp) 占绝大多数
                    OemFamily.Xiaomi => new[]
                    {
                        new DprOption(2.750f, 50),
                        new DprOption(3.000f, 35),
                        new DprOption(2.625f, 15)
                    },
                    // 华为/荣耀 EMUI/HarmonyOS/MagicOS 默认 480dpi(3.0->360dp) 最常见
                    OemFamily.HuaweiHonor => new[]
                    {
                        new DprOption(3.000f, 55),
                        new DprOption(2.750f, 30),
                        new DprOption(2.625f, 15)
                    },
                    // Vivo/iQOO OriginOS 默认 480dpi(3.0->360dp) / 440dpi(2.75->393dp)
                    OemFamily.VivoFamily => new[]
                    {
                        new DprOption(3.000f, 50),
                        new DprOption(2.750f, 30),
                        new DprOption(2.625f, 20)
                    },
                    // OPPO/一加/真我 ColorOS 常见 480dpi(3.0->360dp) / 420dpi(2.625->411dp) / 440dpi(2.75->393dp)
                    OemFamily.OppoFamily => new[]
                    {
                        new DprOption(3.000f, 45),
                        new DprOption(2.625f, 35),
                        new DprOption(2.750f, 20)
                    },
                    // 三星/Pixel/摩托罗拉/华硕/索尼/通用 Android：420dpi(2.625->411dp) 与 480dpi(3.0->360dp) 主流
                    _ => new[]
                    {
                        new DprOption(2.625f, 50),
                        new DprOption(3.000f, 35),
                        new DprOption(2.750f, 15)
                    }
                };
            }

            // 1120 ~ 1149px（如华为 Pocket 2 1136x2690）
            if (physicalWidth < 1150)
            {
                return new[]
                {
                    new DprOption(3.000f, 65), // ~379dp
                    new DprOption(2.750f, 25), // ~413dp
                    new DprOption(2.625f, 10)  // ~433dp
                };
            }

            // 1.5K 中低段（1200x2670 / 1216x2640 / 1220x2712 / 1224x2700 / 1236x2676 / 1240x2772）
            // 仅使用 3.0(480dpi) / 3.25(520dpi) / 3.375(540dpi)，保证 CSS 宽严格落在 356~413px，避免过宽(445px)或过窄(347px)
            if (physicalWidth < 1250)
            {
                return oem switch
                {
                    OemFamily.HuaweiHonor or OemFamily.Xiaomi => new[]
                    {
                        new DprOption(3.000f, 55), // 400~413dp
                        new DprOption(3.250f, 35), // 369~382dp
                        new DprOption(3.375f, 10)  // 356~367dp (540dpi)
                    },
                    _ => new[]
                    {
                        new DprOption(3.000f, 50), // 400~413dp
                        new DprOption(3.250f, 40), // 369~382dp
                        new DprOption(3.375f, 10)  // 356~367dp (540dpi)
                    }
                };
            }

            // 1.5K 高段（1256x2760 / 1260x2800 / 1264x2780 / 1280x2800 / 1316x2832 / 1344x2992）
            if (physicalWidth < 1380)
            {
                return oem switch
                {
                    // Vivo/iQOO 1260px 屏 3.5(560dpi) 整除得 360dp，非常典型
                    OemFamily.VivoFamily => new[]
                    {
                        new DprOption(3.500f, 45),
                        new DprOption(3.250f, 40),
                        new DprOption(3.000f, 15)
                    },
                    OemFamily.HuaweiHonor => new[]
                    {
                        new DprOption(3.250f, 50),
                        new DprOption(3.500f, 35),
                        new DprOption(3.000f, 15)
                    },
                    _ => new[]
                    {
                        new DprOption(3.250f, 50),
                        new DprOption(3.000f, 30),
                        new DprOption(3.500f, 20)
                    }
                };
            }

            // 2K / QHD+（1440x3200 / 1440x3168 / 1440x3120 / 1440x3088）
            if (physicalWidth < 1550)
            {
                return oem switch
                {
                    OemFamily.Xiaomi or OemFamily.VivoFamily => new[]
                    {
                        new DprOption(4.000f, 40), // 640dpi -> 360dp
                        new DprOption(3.500f, 35), // 560dpi -> 411dp
                        new DprOption(3.750f, 25)  // 600dpi -> 384dp
                    },
                    _ => new[]
                    {
                        new DprOption(3.500f, 45), // 560dpi -> 411dp
                        new DprOption(3.750f, 30), // 600dpi -> 384dp
                        new DprOption(4.000f, 25)  // 640dpi -> 360dp
                    }
                };
            }

            // 4K 手机屏（如索尼 Xperia 1644x3840）
            return new[]
            {
                new DprOption(4.000f, 80), // 411dp
                new DprOption(3.750f, 20)  // 438dp
            };
        }

        private static int GetStableRoll(
            string? make,
            string? model,
            int physicalWidth,
            int physicalHeight)
        {
            string key =
                NormalizeKeyPart(make) + "|" +
                NormalizeKeyPart(model) + "|" +
                physicalWidth + "x" +
                physicalHeight;

            return (int)(StableHash32(key) % 100u);
        }

        private static float[] OrderCandidatesByStableWeight(
            DprOption[] options,
            int roll,
            int? sessionSeed,
            int physicalWidth,
            int physicalHeight)
        {
            int totalWeight = 0;
            for (int i = 0; i < options.Length; i++)
                totalWeight += Math.Max(1, options[i].Weight);

            int target = roll % totalWeight;
            int factoryIndex = 0;
            int cumulative = 0;
            for (int i = 0; i < options.Length; i++)
            {
                cumulative += Math.Max(1, options[i].Weight);
                if (target < cumulative)
                {
                    factoryIndex = i;
                    break;
                }
            }

            int selectedIndex = factoryIndex;
            if (sessionSeed.HasValue && options.Length > 1)
            {
                // 75% 保持出厂默认密度，25% 模拟真实用户调整系统“显示大小”到相邻标准档位
                uint userHash = StableHash32($"{sessionSeed.Value}|display-size|{physicalWidth}x{physicalHeight}");
                if (userHash % 100u >= 75u)
                {
                    int offset = 1 + (int)((userHash / 100u) % (uint)(options.Length - 1));
                    selectedIndex = (factoryIndex + offset) % options.Length;
                }
            }

            var ordered = new List<float>(options.Length) { options[selectedIndex].Dpr };
            if (selectedIndex != factoryIndex)
                ordered.Add(options[factoryIndex].Dpr);
            for (int i = 0; i < options.Length; i++)
            {
                if (i != selectedIndex && i != factoryIndex)
                    ordered.Add(options[i].Dpr);
            }

            return ordered.ToArray();
        }

        private static DeviceProfileResult? TryBuildCandidate(
            int physicalWidth,
            int physicalHeight,
            float dpr,
            bool suspiciousInput,
            int priorityRank)
        {
            if (dpr < MinDpr || dpr > MaxDpr)
                return null;

            int cssWidth = CalculateCss(physicalWidth, dpr);
            int cssHeight = CalculateCss(physicalHeight, dpr);

            if (cssWidth < MinCssWidth ||
                cssWidth > MaxCssWidth ||
                cssHeight < MinCssHeight ||
                cssHeight > MaxCssHeight)
            {
                return null;
            }

            double cssRatio = (double)cssHeight / cssWidth;
            if (cssRatio < MinPhoneRatio - 0.05 || cssRatio > MaxPhoneRatio + 0.05)
                return null;

            double dprX = (double)physicalWidth / cssWidth;
            double dprY = (double)physicalHeight / cssHeight;

            // 按真实 Android 规则直接 round(phys / dpr)，正常情况下 DprX 与 DprY 误差极小
            double score =
                Math.Abs(dprX - dprY) * 35.0 +
                Math.Abs(dprX - dpr) * 8.0 +
                Math.Abs(dprY - dpr) * 8.0 +
                priorityRank * 0.5;

            if (suspiciousInput)
                score += 25.0;

            return new DeviceProfileResult
            {
                PhysicalWidth = physicalWidth,
                PhysicalHeight = physicalHeight,
                CssWidth = cssWidth,
                CssHeight = cssHeight,
                DeviceScaleFactor = RoundDpr(dpr),
                DprX = dprX,
                DprY = dprY,
                Score = score,
                IsSuspiciousInput = suspiciousInput,
                IsFallback = false
            };
        }

        private static DeviceProfileResult BuildFallback(
            int physicalWidth,
            int physicalHeight,
            bool suspiciousInput,
            float primaryDpr)
        {
            float dpr = Math.Clamp(primaryDpr, MinDpr, MaxDpr);
            int cssWidth = CalculateCss(physicalWidth, dpr);
            int cssHeight = CalculateCss(physicalHeight, dpr);

            if (!suspiciousInput)
            {
                // 尽量把非标准手机分辨率调到最接近合理宽度的标准 DPR
                float bestDpr = dpr;
                double bestDistance = double.MaxValue;
                foreach (float candidate in StandardMarketDprs)
                {
                    int w = CalculateCss(physicalWidth, candidate);
                    double dist = Math.Abs(w - 390);
                    if (w >= MinCssWidth && w <= MaxCssWidth && dist < bestDistance)
                    {
                        bestDistance = dist;
                        bestDpr = candidate;
                    }
                }
                dpr = bestDpr;
                cssWidth = CalculateCss(physicalWidth, dpr);
                cssHeight = CalculateCss(physicalHeight, dpr);
            }

            return new DeviceProfileResult
            {
                PhysicalWidth = physicalWidth,
                PhysicalHeight = physicalHeight,
                CssWidth = cssWidth,
                CssHeight = cssHeight,
                DeviceScaleFactor = RoundDpr(dpr),
                DprX = (double)physicalWidth / cssWidth,
                DprY = (double)physicalHeight / cssHeight,
                Score = 9999.0,
                IsSuspiciousInput = suspiciousInput,
                IsFallback = true
            };
        }

        private static int CalculateCss(int physical, float dpr)
        {
            return (int)Math.Round(
                physical / (double)dpr,
                MidpointRounding.AwayFromZero);
        }

        private static float RoundDpr(float dpr)
        {
            return (float)Math.Round(
                dpr,
                3,
                MidpointRounding.AwayFromZero);
        }

        private static string NormalizeKeyPart(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            return value.Trim().ToLowerInvariant();
        }

        /*
         * 固定 FNV-1a 32-bit。
         * 不使用 string.GetHashCode()，保证跨进程/跨运行稳定一致。
         */
        private static uint StableHash32(string value)
        {
            const uint offsetBasis = 2166136261;
            const uint prime = 16777619;

            uint hash = offsetBasis;
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= prime;
            }

            return hash;
        }
    }
}
