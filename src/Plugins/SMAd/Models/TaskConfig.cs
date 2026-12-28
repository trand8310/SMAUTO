using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SMAd.Models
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
        public SMAd.DeviceEmulation.DeviceDisplayProfile? DisplayProfile { get; set; }
        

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
    }
}
