

namespace TaskWorker.PlaywrightHumanInput
{
    using Newtonsoft.Json.Linq;
    using System.Security.Cryptography;
    using System.Text;

    public static class StableSeed
    {

        public static int Create(JObject source)
        {
            string value = BuildDeviceIdentityKey(source);
            return HashToPositiveInt(value);
        }

        /// <summary>
        /// 结合设备信息与网络信息（出口 IP / 代理节点 / 时区 / 运营商 / 城市）生成稳定种子：
        /// 同一设备 + 同一网络永远产出相同种子；同一设备切换不同 IP 时自动分化出不同指纹种子。
        /// </summary>
        public static int CreateWithNetwork(JObject source)
        {
            string deviceKey = BuildDeviceIdentityKey(source);
            string networkKey = BuildNetworkIdentityKey(source);

            string combined = string.IsNullOrEmpty(networkKey)
                ? deviceKey
                : $"{deviceKey}||net:{networkKey}";

            return HashToPositiveInt(combined);
        }

        private static string BuildDeviceIdentityKey(JObject source)
        {
            // 兼容传入 taskArgs（含 dev 子节点）或直接传入 dev 对象
            var dev = source["dev"] as JObject ?? source;

            string make =
                Normalize(dev.SelectToken("make")?.Value<string>());

            string model =
                Normalize(dev.SelectToken("model")?.Value<string>());

            string imei =
                Normalize(dev.SelectToken("imei")?.Value<string>());

            string androidId =
                Normalize(dev.SelectToken("androidid")?.Value<string>());

            string mac =
                NormalizeMac(
                    dev.SelectToken("mac")?.Value<string>());

            string oaid =
                Normalize(dev.SelectToken("oaid")?.Value<string>());

            string idfa =
                Normalize(dev.SelectToken("idfa")?.Value<string>());

            string fingerprint =
                Normalize(dev.SelectToken("fingerprint")?.ToString());

            string ua =
                Normalize(dev.SelectToken("ua")?.Value<string>());

            // 优先使用相对稳定的设备身份
            string identity;

            if (!string.IsNullOrWhiteSpace(imei))
            {
                identity = $"imei:{imei}";
            }
            else if (!string.IsNullOrWhiteSpace(androidId))
            {
                identity = $"androidid:{androidId}";
            }
            else if (!string.IsNullOrWhiteSpace(mac))
            {
                identity = $"mac:{mac}";
            }
            else if (!string.IsNullOrWhiteSpace(oaid))
            {
                identity = $"oaid:{oaid}";
            }
            else if (!string.IsNullOrWhiteSpace(idfa))
            {
                identity = $"idfa:{idfa}";
            }
            else if (!string.IsNullOrWhiteSpace(fingerprint))
            {
                identity = $"fp:{fingerprint}";
            }
            else if (!string.IsNullOrWhiteSpace(ua))
            {
                identity = $"ua:{ua}";
            }
            else
            {
                identity = "unknown";
            }

            return $"{make}|{model}|{identity}";
        }

        private static string BuildNetworkIdentityKey(JObject source)
        {
            var ipInfo = source["ipInfo"] as JObject ?? source["ipinfo"] as JObject;

            string ip = Normalize(
                source.SelectToken("realIp")?.Value<string>()
                ?? ipInfo?.SelectToken("ip")?.Value<string>()
                ?? ipInfo?.SelectToken("query")?.Value<string>());

            if (string.IsNullOrWhiteSpace(ip))
            {
                ip = NormalizeProxyEndpoint(source.SelectToken("proxy_server")?.Value<string>());
            }

            string tz = Normalize(
                ipInfo?.SelectToken("timezone")?.Value<string>()
                ?? ipInfo?.SelectToken("time_zone")?.Value<string>()
                ?? ipInfo?.SelectToken("tz")?.Value<string>());

            string isp = Normalize(
                ipInfo?.SelectToken("isp")?.Value<string>()
                ?? ipInfo?.SelectToken("org")?.Value<string>()
                ?? ipInfo?.SelectToken("as")?.Value<string>());

            string city = Normalize(
                ipInfo?.SelectToken("city")?.Value<string>()
                ?? ipInfo?.SelectToken("regionName")?.Value<string>()
                ?? ipInfo?.SelectToken("region")?.Value<string>());

            if (string.IsNullOrEmpty(ip) && string.IsNullOrEmpty(tz) &&
                string.IsNullOrEmpty(isp) && string.IsNullOrEmpty(city))
            {
                return string.Empty;
            }

            return $"{ip}|{tz}|{isp}|{city}";
        }

        private static string NormalizeProxyEndpoint(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var text = raw.Trim();
            // 去掉代理认证信息（user:pass@），仅保留代理出口 host:port
            int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            string authority = schemeEnd >= 0 ? text[(schemeEnd + 3)..] : text;
            int slashIdx = authority.IndexOf('/');
            if (slashIdx >= 0) authority = authority[..slashIdx];
            int atIdx = authority.LastIndexOf('@');
            if (atIdx >= 0) authority = authority[(atIdx + 1)..];
            return Normalize(authority);
        }

        private static int HashToPositiveInt(string value)
        {
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return BitConverter.ToInt32(bytes, 0) & 0x7FFFFFFF;
        }

        /// <summary>
        /// 按固定子域从设备稳定种子派生独立的确定性 Random，避免调用顺序变化互相影响。
        /// </summary>
        public static Random CreateRandom(int baseSeed, string domain)
        {
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{baseSeed}|{domain}"));
            int derived = BitConverter.ToInt32(bytes, 0) & 0x7FFFFFFF;
            return new Random(derived);
        }

        /// <summary>
        /// 当接口未提供有效 fingerprint 时，基于设备种子派生稳定的正整数指纹编号。
        /// </summary>
        public static uint DeriveFingerprint(int baseSeed)
        {
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{baseSeed}|fingerprint"));
            uint raw = BitConverter.ToUInt32(bytes, 0) & 0x7FFFFFFFu;
            return 100000u + (raw % 2000000000u);
        }

        private static string Normalize(string? value)
        {
            return (value ?? string.Empty)
                .Trim()
                .ToLowerInvariant();
        }

        private static string NormalizeMac(string? value)
        {
            return Normalize(value)
                .Replace(":", "")
                .Replace("-", "");
        }
    }


}
