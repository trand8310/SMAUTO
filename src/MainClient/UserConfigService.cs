
using Newtonsoft.Json;
using QTP.Common.Infrastructure;



namespace MainClient
{
    public static class UserConfigService
    {
        public static readonly string FilePath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.user.json");


        public static void Init(AppSettings appSettings)
        {
            if (!File.Exists(UserConfigService.FilePath))
            {
                appSettings.FetchTaskInterval = 1000;
                appSettings.MaximumConcurrency = 1;
                appSettings.MainResetTimeout = 65;
                appSettings.PageloadedDelay = "8-12";
                appSettings.PageLoadingTimeout = 20;
                appSettings.Multiple = 1;
                // 新配置默认每次任务在 1-3 个 PV 之间随机抽样，而不是固定单个值。
                appSettings.PVOverride = "1-3";
                appSettings.UVOverride = "1";
                appSettings.UVsTriggerOne = true;
                appSettings.PVsTriggerOne = true;
                appSettings.IpTtl = 180;
                appSettings.DevApiUrl = "http://211.154.24.179:9000/api/fingerprint.php";
                appSettings.TaskApiUrl = "http://117.21.200.221/client-v5.php";
                appSettings.IsHiddenMode = true;
                appSettings.IsProxyMode = true;
                appSettings.AutoUpdate = false;
            }
        }

        private static readonly object SaveLock = new();

        public static void Save<T>(string sectionName, T value)
        {
            lock (SaveLock)
            {
                Dictionary<string, object> root;
                if (File.Exists(FilePath))
                {
                    try
                    {
                        root = JsonConvert.DeserializeObject<Dictionary<string, object>>(File.ReadAllText(FilePath)) ?? new();
                    }
                    catch
                    {
                        root = new();
                    }
                }
                else
                {
                    root = new();
                }
                root[sectionName] = value!;
                string json = JsonConvert.SerializeObject(root, Formatting.Indented);
                string tmpPath = FilePath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, FilePath, overwrite: true);
            }
        }
    }

}
