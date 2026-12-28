using Newtonsoft.Json.Linq;
using TaskWorker.PlaywrightHumanInput;
using System.Globalization;

namespace TaskWorker
{
    /// <summary>
    /// 结合设备+网络稳定种子与目标时区的当地时段，生成符合真机规律与 Chrome 量化规范的
    /// --netinfo 和 --battery 启动参数：
    /// 1) 同一时间窗内（30 分钟桶）同一设备+网络完全稳定，不抖动；
    /// 2) 跨时段遵循真机昼夜作息（上午高电少充、下午消耗、夜间高充电概率）；
    /// 3) Wi-Fi 与 4G 分别建模，严格遵循 Chrome Blink rtt (25/50ms 步进) 与 downlink (0.05 Mbps 步进，上限 10.0) 规范。
    /// </summary>
    public static class MobileEnvironmentProfile
    {
        private static readonly int[] WifiRttPool = { 50, 50, 50, 100 };
        private static readonly int[] CellularRttPool = { 50, 100, 100, 150 };

        public static string BuildNetInfoArgument(
            int deviceSeed,
            JToken? ipInfo,
            string? timeZoneId,
            DateTime? utcNow = null)
        {
            var localNow = ToTargetLocalTime(utcNow ?? DateTime.UtcNow, timeZoneId);
            bool isNight = localNow.Hour >= 21 || localNow.Hour < 8;

            string isp = (
                ipInfo?.SelectToken("isp")?.Value<string>()
                ?? ipInfo?.SelectToken("org")?.Value<string>()
                ?? ipInfo?.SelectToken("as")?.Value<string>()
                ?? string.Empty).Trim().ToLowerInvariant();

            int wifiProbability = ResolveWifiProbability(isp, isNight);

            // 同一设备+网络长期保持稳定的网络接入类型与基线质量（跨会话不剧烈跳变）
            var netRng = StableSeed.CreateRandom(deviceSeed, "netinfo-v2");
            bool isWifi = netRng.Next(0, 100) < wifiProbability;
            string netType = isWifi ? "wifi" : "cellular";

            int rtt;
            double downlink;
            if (isWifi)
            {
                rtt = WifiRttPool[netRng.Next(0, WifiRttPool.Length)];
                // Chrome 真机 Wi-Fi 常见 7.50 ~ 10.00 Mbps（0.05 步进，约 35% 触顶 10.0）
                if (netRng.Next(0, 100) < 35)
                {
                    downlink = 10.0;
                }
                else
                {
                    int steps = netRng.Next(150, 201); // 7.50 .. 10.00
                    downlink = steps * 0.05;
                }
            }
            else
            {
                rtt = CellularRttPool[netRng.Next(0, CellularRttPool.Length)];
                // Chrome 真机 4G 常见 2.50 ~ 8.50 Mbps（0.05 步进）
                int steps = netRng.Next(50, 171); // 2.50 .. 8.50
                downlink = steps * 0.05;
            }

            // chromium135_v2 的 dynamic 已改造为按 session_seed 确定性微调且上限 10.0，跨 Tab/渲染进程完全稳定
            return string.Create(
                CultureInfo.InvariantCulture,
                $"--netinfo=4g,{netType},{rtt},{downlink:0.##},Infinity,0,dynamic");
        }

        /// <summary>
        /// 从 ipInfo（运营商/ISP/ASN 名称）解析顶部状态栏显示的运营商名（如 中国移动 / 中国电信 / 中国联通），
        /// 供 chromium135_v2 的 --carrier 参数绘制在顶部状态栏最左侧（时间自动后移）。
        /// </summary>
        public static string ResolveCarrierName(int deviceSeed, JToken? ipInfo, string? timeZoneId)
        {
            string explicitCarrier = (ipInfo?.SelectToken("carrier")?.Value<string>() ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(explicitCarrier))
                return NormalizeCarrierLabel(explicitCarrier);

            string raw = string.Join(" ", new[]
            {
                ipInfo?.SelectToken("isp")?.Value<string>(),
                ipInfo?.SelectToken("org")?.Value<string>(),
                ipInfo?.SelectToken("as")?.Value<string>(),
                ipInfo?.SelectToken("isp_name")?.Value<string>(),
                ipInfo?.SelectToken("operator")?.Value<string>(),
            }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();

            if (!string.IsNullOrWhiteSpace(raw))
            {
                string mapped = NormalizeCarrierLabel(raw);
                if (!string.IsNullOrWhiteSpace(mapped))
                    return mapped;
            }

            // 中国时区且未解析到明确运营商时，按国内市场占比基于稳定种子兜底（移动50% / 电信30% / 联通20%）
            bool isChinaTz = string.IsNullOrWhiteSpace(timeZoneId) ||
                timeZoneId.StartsWith("Asia/Shanghai", StringComparison.OrdinalIgnoreCase) ||
                timeZoneId.StartsWith("Asia/Chongqing", StringComparison.OrdinalIgnoreCase) ||
                timeZoneId.StartsWith("Asia/Harbin", StringComparison.OrdinalIgnoreCase) ||
                timeZoneId.StartsWith("Asia/Urumqi", StringComparison.OrdinalIgnoreCase);

            if (isChinaTz)
            {
                var rng = StableSeed.CreateRandom(deviceSeed, "carrier-v1");
                int roll = rng.Next(0, 100);
                if (roll < 50) return "中国移动";
                if (roll < 80) return "中国电信";
                return "中国联通";
            }

            return string.Empty;
        }

        public static string? BuildCarrierArgument(int deviceSeed, JToken? ipInfo, string? timeZoneId)
        {
            string name = ResolveCarrierName(deviceSeed, ipInfo, timeZoneId);
            return string.IsNullOrWhiteSpace(name) ? null : $"--carrier=\"{name}\"";
        }

        private static string NormalizeCarrierLabel(string raw)
        {
            string lower = raw.Trim().ToLowerInvariant();
            if (lower.Contains("移动") || lower.Contains("china mobile") || lower.Contains("cmnet") || lower.Contains("cmcc") || lower.Contains("铁通"))
                return "中国移动";
            if (lower.Contains("电信") || lower.Contains("china telecom") || lower.Contains("chinanet") || lower.Contains("chinatelecom"))
                return "中国电信";
            if (lower.Contains("联通") || lower.Contains("china unicom") || lower.Contains("unicom") || lower.Contains("cncgroup"))
                return "中国联通";
            if (lower.Contains("广电") || lower.Contains("cbn"))
                return "中国广电";
            if (lower.Contains("教育网") || lower.Contains("cernet"))
                return "中国教育网";
            if (lower.Contains("verizon")) return "Verizon";
            if (lower.Contains("at&t") || lower.Contains("att")) return "AT&T";
            if (lower.Contains("t-mobile") || lower.Contains("tmobile")) return "T-Mobile";
            if (lower.Contains("vodafone")) return "Vodafone";
            if (lower.Contains("softbank")) return "SoftBank";
            if (lower.Contains("docomo")) return "docomo";
            if (lower.Contains("kddi") || lower.Contains(" au ")) return "au";
            if (lower.Contains("orange")) return "Orange";

            // 如果本身是很短的中文/英文名称（<= 8 字符），直接展示
            var trimmed = raw.Trim();
            if (trimmed.Length <= 8)
                return trimmed;
            return string.Empty;
        }

        public static string BuildBatteryArgument(
            int deviceSeed,
            string? timeZoneId,
            DateTime? utcNow = null)
        {
            var localNow = ToTargetLocalTime(utcNow ?? DateTime.UtcNow, timeZoneId);
            int hour = localNow.Hour;

            // 同一天内按 30 分钟时间桶稳定，短时间复访完全一致，跨时段自然随昼夜作息演进
            int slot30 = hour * 2 + (localNow.Minute / 30);
            string slotDomain = $"battery-v2|{localNow:yyyyMMdd}|{slot30}";
            var slotRng = StableSeed.CreateRandom(deviceSeed, slotDomain);
            var deviceRng = StableSeed.CreateRandom(deviceSeed, "battery-device-v2");

            int chargeProbability;
            int dischargeMinPct, dischargeMaxPct;
            int chargeMinPct, chargeMaxPct;

            if (hour >= 7 && hour < 12)
            {
                // 上午：刚充满拔电为主，高电量、低充电率
                chargeProbability = 15;
                dischargeMinPct = 65;
                dischargeMaxPct = 95;
                chargeMinPct = 55;
                chargeMaxPct = 95;
            }
            else if (hour >= 12 && hour < 18)
            {
                // 下午：持续使用消耗，中段电量
                chargeProbability = 20;
                dischargeMinPct = 35;
                dischargeMaxPct = 80;
                chargeMinPct = 30;
                chargeMaxPct = 85;
            }
            else if (hour >= 18 && hour < 22)
            {
                // 晚间：电量偏低，部分用户边玩边充
                chargeProbability = 35;
                dischargeMinPct = 22;
                dischargeMaxPct = 68;
                chargeMinPct = 25;
                chargeMaxPct = 80;
            }
            else
            {
                // 夜间 22:00~07:00：在家充电概率高
                chargeProbability = 55;
                dischargeMinPct = 25;
                dischargeMaxPct = 75;
                chargeMinPct = 35;
                chargeMaxPct = 95;
            }

            bool isCharging = slotRng.Next(0, 100) < chargeProbability;
            if (isCharging)
            {
                int percent = slotRng.Next(chargeMinPct, chargeMaxPct + 1);
                // 满电快充 0->80% 约 30~75 分钟，后 20% 涓流约 20~50 分钟（同一设备充电能力稳定）
                int fastChargeSeconds = deviceRng.Next(1800, 4501);
                int slowChargeSeconds = deviceRng.Next(1200, 3001);

                double remainingSeconds = percent < 80
                    ? (80 - percent) / 80.0 * fastChargeSeconds + slowChargeSeconds
                    : (100 - percent) / 20.0 * slowChargeSeconds;

                int chargingTime = Math.Max(600, (int)Math.Round(remainingSeconds / 300.0) * 300);
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"--battery=1,{chargingTime},Infinity,{percent / 100.0:0.00},dynamic");
            }
            else
            {
                int percent = slotRng.Next(dischargeMinPct, dischargeMaxPct + 1);
                // 同一设备满电亮屏续航约 5~11 小时
                int fullBatterySeconds = deviceRng.Next(5 * 3600, 11 * 3600 + 1);
                int remainingSeconds = (int)Math.Round(fullBatterySeconds * percent / 100.0);
                remainingSeconds = Math.Max(900, (int)Math.Round(remainingSeconds / 900.0) * 900);

                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"--battery=0,Infinity,{remainingSeconds},{percent / 100.0:0.00},dynamic");
            }
        }

        private static int ResolveWifiProbability(string ispLower, bool isNight)
        {
            if (string.IsNullOrEmpty(ispLower))
                return isNight ? 80 : 65;

            bool looksCellular =
                ispLower.Contains("cmnet") ||
                ispLower.Contains("mobile") ||
                ispLower.Contains("cellular") ||
                ispLower.Contains("lte") ||
                ispLower.Contains("wireless") ||
                ispLower.Contains("wap");

            bool looksBroadband =
                ispLower.Contains("broadband") ||
                ispLower.Contains("telecom") ||
                ispLower.Contains("chinanet") ||
                ispLower.Contains("unicom") ||
                ispLower.Contains("cncgroup") ||
                ispLower.Contains("fiber") ||
                ispLower.Contains("cable") ||
                ispLower.Contains("dsl");

            if (looksCellular && !looksBroadband)
                return isNight ? 55 : 40;

            if (looksBroadband)
                return isNight ? 85 : 75;

            return isNight ? 80 : 65;
        }

        private static DateTime ToTargetLocalTime(DateTime utcNow, string? timeZoneId)
        {
            var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
            if (!string.IsNullOrWhiteSpace(timeZoneId))
            {
                try
                {
                    var tz = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim());
                    return TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
                }
                catch
                {
                    // 非标准时区名时回退东八区（中国业务默认）
                }
            }

            return utc.AddHours(8);
        }
    }
}
