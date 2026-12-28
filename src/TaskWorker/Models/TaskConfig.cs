using Newtonsoft.Json.Linq;
using QTP.Common.Infrastructure;
using QTP.Common;
using TaskWorker.PlaywrightHumanInput;

namespace TaskWorker.Models
{
    public sealed class TaskConfig
    {
        public string UniqueId { get; set; } = "";
        public JObject TaskArgs { get; set; } = default!;
        public CancellationTokenSource LinkedCts { get; set; } = default!;

        public int TaskId { get; set; }
        public string TaskUrl { get; set; } = "";
        public int SleepMs { get; set; }
        public bool IsLocalAdWord { get; set; }
        public int PageLoadingTimeoutMs { get; set; }
        public int PageLoadedDelayMs { get; set; }

        public int HomepageTrigger { get; set; }
        public bool PriorityNon1688 { get; set; }

        public string UserAgent { get; set; } = "";
        public int Os { get; set; }
        public float DeviceScale { get; set; }
        public int Sw { get; set; }
        public int Sh { get; set; }
        public int ScreenWidth { get; set; }
        public int ScreenHeight { get; set; }
        public TaskWorker.DeviceEmulation.DeviceDisplayProfile? DisplayProfile { get; set; }

        public string WordName { get; set; } = "";
        public bool NoTrigger1688 { get; set; }
        public bool CleaningWords { get; set; }
        public bool NotTriggerDownload { get; set; }
        public bool PvsTriggerOne { get; set; }
        public int CurrentUV { get; set; }

        public string KernelVersion { get; set; } = "135.0.7049.111";
        public int MaxTouchPoints { get; set; }
        public int ProcessIndex { get; set; }

        public bool IsTest { get; set; }
        public int TotalPV { get; set; }

        public string CacheDir { get; set; } = "";
        public string UserDataDir { get; set; } = "";

        public static TaskConfig Parse(AppSettings settings, string uniqueId, JObject taskArgs, CancellationTokenSource linkedCts)
        {

            var os = taskArgs.SelectToken("os")!.Value<int>();
            var make = taskArgs.SelectToken("dev.make")?.Value<string>() ?? "default";
            var model = taskArgs.SelectToken("dev.model")?.Value<string>() ?? "default";
            var sw1 = taskArgs.SelectToken("dev.sw")?.Value<int?>() ?? 1080;
            var sh1 = taskArgs.SelectToken("dev.sh")?.Value<int?>() ?? 1920;
            float deviceScale = 1.0f;
            int sw = 0;
            int sh = 0;
            if (os == 1 || os == 2)
            {
                // 忽略接口中的 dev.ratio（如 ppi/160 算出的非标准小数），统一采用 AndroidViewportMatcher 演化的市场合理 DPR
                // 传入设备+网络稳定种子：75% 保持该型号出厂默认密度，25% 模拟用户调整“显示大小”的相邻标准档位
                int sessionSeed = StableSeed.CreateWithNetwork(taskArgs);
                var profileResult = AndroidViewportMatcher.Match(sw1, sh1, make, model, sessionSeed);
                deviceScale = profileResult.DeviceScaleFactor;
                sw = profileResult.CssWidth;
                sh = profileResult.CssHeight;
            }
            else
            {
                var profileResult = WindowsViewportMatcher.Match(sw1, sh1);
                deviceScale = profileResult.DeviceScaleFactor;
                sw = profileResult.CssWidth;
                sh = profileResult.CssHeight;
            }

            var explicitDpr = taskArgs.SelectToken("dev.dpr")?.Value<float?>();
            if (explicitDpr.HasValue)
            {
                if (!float.IsFinite(explicitDpr.Value) || explicitDpr.Value <= 0)
                    throw new ArgumentOutOfRangeException("dev.dpr", "DPR must be finite and positive.");
                deviceScale = explicitDpr.Value;
                sw = checked((int)Math.Round(sw1 / (double)deviceScale, MidpointRounding.AwayFromZero));
                sh = checked((int)Math.Round(sh1 / (double)deviceScale, MidpointRounding.AwayFromZero));
            }
            sw = taskArgs.SelectToken("dev.cssWidth")?.Value<int?>() ?? sw;
            sh = taskArgs.SelectToken("dev.cssHeight")?.Value<int?>() ?? sh;

            var maxTouchPoints = os == 1 || os == 2 ? 5 : 0;

            var kernelVersion = taskArgs.SelectToken("kernelVersion")?.Value<string>() ?? settings.KernelVersion;
            var processIndex = taskArgs.SelectToken("processIndex")?.Value<int>() ?? 1;
            var cacheName = taskArgs.SelectToken("cacheName")?.Value<string>() ?? throw new ArgumentException("缺少 cacheName");

            return new TaskConfig
            {
                UniqueId = uniqueId,
                TaskArgs = taskArgs,
                LinkedCts = linkedCts,

                TaskId = taskArgs.SelectToken("task.id")!.Value<int>(),
                TaskUrl = taskArgs.SelectToken("task.url")?.Value<string>() ?? throw new ArgumentException("缺少 task.url"),
                SleepMs = ParseSleepMilliseconds(taskArgs),
                IsLocalAdWord = taskArgs.SelectToken("isLocalAdWord")?.Value<bool>() ?? false,
                PageLoadingTimeoutMs = taskArgs.SelectToken("pageLoadingTimeout")?.Value<int>() * 1000 ?? 30000,
                PageLoadedDelayMs = ParsePageLoadedDelayMilliseconds(taskArgs),
                HomepageTrigger = taskArgs.SelectToken("hompageTrigger")?.Value<int>() ?? 0,
                PriorityNon1688 = taskArgs.SelectToken("priorityNon1688")?.Value<bool>() ?? false,
                UserAgent = taskArgs.SelectToken("dev.ua")?.Value<string>() ?? throw new ArgumentException("缺少 dev.ua"),
                Os = os,
                DeviceScale = deviceScale,
                Sw = sw,
                Sh = sh,
                ScreenWidth = sw1,
                ScreenHeight = sh1,
                WordName = taskArgs.SelectToken("wordname")?.Value<string>() ?? "default",
                NoTrigger1688 = taskArgs.SelectToken("noTrigger1688")?.Value<bool>() ?? false,
                CleaningWords = taskArgs.SelectToken("cleaningWords")?.Value<bool>() ?? false,
                NotTriggerDownload = taskArgs.SelectToken("notTriggerDownload")?.Value<bool>() ?? false,
                PvsTriggerOne = taskArgs.SelectToken("pvsTriggerOne")?.Value<bool>() ?? true,
                CurrentUV = taskArgs.SelectToken("currentUV")?.Value<int>() ?? 0,

                KernelVersion = kernelVersion,
                MaxTouchPoints = maxTouchPoints,
                ProcessIndex = processIndex,

                IsTest = taskArgs.SelectToken("isTest")?.Value<bool>() ?? false,
                TotalPV = taskArgs.SelectToken("totalPV")?.Value<int>() ?? 1,

                CacheDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Temp", "Chrome", kernelVersion, "User_Cache", cacheName),
                UserDataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Temp", "Chrome", kernelVersion, "User_Data", $"{processIndex}_{Guid.NewGuid():n}")
            };
        }

        private static int ParsePageLoadedDelayMilliseconds(JObject taskArgs)
        {
            var pageloadedDelay = CommonHelper.RandomRange(8000, 15000);
            var token = taskArgs.SelectToken("pageloadedDelay");
            if (token == null)
                return pageloadedDelay;

            var str = token.Value<string>();
            if (string.IsNullOrWhiteSpace(str))
                return pageloadedDelay;

            if (str.Contains("-"))
            {
                var values = str.Split('-', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => Convert.ToInt32(s))
                    .ToArray();

                if (values.Length == 2)
                    return CommonHelper.RandomRange(values[0] * 1000, values[1] * 1000);
            }

            if (int.TryParse(str, out var v))
                return v * 1000;

            return pageloadedDelay;
        }
        private static int ParseSleepMilliseconds(JToken taskArgs, int defaultMinMs = 8000, int defaultMaxMs = 15000)
        {
            var sleep = CommonHelper.RandomRange(defaultMinMs, defaultMaxMs);

            var sleepText = taskArgs.SelectToken("task.sleep")?.Value<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(sleepText))
                return sleep;

            if (sleepText.Contains('-'))
            {
                var parts = sleepText
                    .Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                if (parts.Length == 2 &&
                    int.TryParse(parts[0], out var minSeconds) &&
                    int.TryParse(parts[1], out var maxSeconds) &&
                    minSeconds >= 0 &&
                    maxSeconds >= 0)
                {
                    if (minSeconds > maxSeconds)
                        (minSeconds, maxSeconds) = (maxSeconds, minSeconds);

                    return CommonHelper.RandomRange(minSeconds * 1000, maxSeconds * 1000);
                }
            }
            else if (int.TryParse(sleepText, out var seconds) && seconds >= 0)
            {
                return seconds * 1000;
            }

            return sleep;
        }
    }
}
