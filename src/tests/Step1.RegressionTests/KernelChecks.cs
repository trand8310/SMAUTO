using System.IO.Compression;
using MainClient.Browser;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QTP.Common;
using QTP.Common.Infrastructure;
using QTP.Common.Models;
using QTP.Models;
using TaskWorker.Models;

internal static class KernelChecks
{
    public static void Run(Action<bool, string> check)
    {
        const string old = "135.0.9.9", latest = "135.0.9.110", other = "144.0.1.1", missing = "147.0.0.1";
        string root = Directory.CreateTempSubdirectory("SMAUTO-kernels-").FullName;
        try
        {
            var catalog = new KernelCatalog(root);
            var settings = JsonConvert.DeserializeObject<AppSettings>($"{{KernelVersion:'{old}'}}")!;
            void Install(string version, bool complete = true)
            {
                var zip = Path.Combine(root, version + ".zip");
                using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                {
                    using (var file = archive.CreateEntry("chrome.exe").Open()) file.WriteByte(1);
                    if (complete)
                    {
                        using var file = archive.CreateEntry($"{version}/chrome.dll").Open();
                        file.WriteByte(1);
                    }
                }
                catalog.Install(zip, version, default);
            }
            bool InvalidPlan()
            {
                try { _ = new KernelSelector(settings, catalog); return false; }
                catch (InvalidOperationException) { return true; }
            }

            check(InvalidPlan() && catalog.Stamp("../chrome") == null && !KernelCatalog.Valid("135.0.0.1/path"),
                "拒绝无效版本路径与缺失的固定内核");
            Install(old);
            Install(latest);
            Install(other);
            try { Install(missing, false); throw new Exception("接受了不完整的内核包"); }
            catch (InvalidDataException) { check(!Directory.Exists(Path.Combine(root, missing)), "解压校验失败不发布残缺版本"); }
            var replacement = Path.Combine(root, "replacement.zip");
            using (var zip = ZipFile.Open(replacement, ZipArchiveMode.Create))
            {
                using (var file = zip.CreateEntry("chrome.exe").Open()) file.WriteByte(2);
                using (var file = zip.CreateEntry($"{old}/chrome.dll").Open()) file.WriteByte(3);
            }
            var target = Path.Combine(root, old);
            var previousFile = Path.Combine(target, "old-only.txt");
            File.WriteAllText(previousFile, "keep");
            catalog.Install(replacement, old, default);
            check(File.Exists(previousFile) && File.ReadAllBytes(Path.Combine(target, "chrome.exe"))[0] == 1,
                "普通安装保留完整的同版本目录");
            try { catalog.Install(Path.Combine(root, missing + ".zip"), old, default, replaceInstalled: true); throw new Exception("覆盖接受了残缺包"); }
            catch (InvalidDataException) { check(File.Exists(previousFile), "覆盖包校验失败时保留旧目录"); }
            try { catalog.Install(replacement, old, new CancellationToken(true), replaceInstalled: true); throw new Exception("未响应取消"); }
            catch (OperationCanceledException) { check(File.Exists(previousFile), "取消重装不改动已安装版本"); }
            catalog.Install(replacement, old, default, replaceInstalled: true);
            check(!File.Exists(previousFile) && File.ReadAllBytes(Path.Combine(target, "chrome.exe"))[0] == 2 &&
                File.ReadAllBytes(Path.Combine(target, old, "chrome.dll"))[0] == 3,
                "确认覆盖后整目录切换，新旧内容不混用");
            var backup = Directory.GetDirectories(root, old + ".backup-*").Single();
            check(File.Exists(Path.Combine(backup, "old-only.txt")) &&
                File.ReadAllBytes(Path.Combine(backup, "chrome.exe"))[0] == 1 &&
                File.ReadAllBytes(Path.Combine(root, other, "chrome.exe"))[0] == 1 &&
                !Directory.EnumerateDirectories(root, ".install-*").Any(),
                "重装备份旧目录并清理临时目录，其他版本不变");
            check(catalog.List(settings, [old, missing, "bad"]).SequenceEqual([missing, other, latest, old]),
                "合并服务器、本地和旧配置并按数字排序");
            check(new KernelSelector(settings, catalog).Choose(OSType.ANDROID, $"Chrome/{other}").Version == old,
                "旧配置默认使用固定内核，无须多版本测试");
            settings.IsHiddenMode = true;
            settings.KernelSelectionMode = KernelSelectionMode.UserAgent;
            settings.KernelVersions = [.. new[] { old, latest, other, missing }.Select(v =>
                new KernelProfile { Version = v, Enabled = true, HeadlessCheck = catalog.Stamp(v) ?? "" })];
            var plan = new KernelSelector(settings, catalog);
            const string ua = $"Mozilla/5.0 (Linux; Android 13; wv) Version/4.0 Chrome/{old} Mobile Safari/537.36";
            var exact = plan.Choose(OSType.ANDROID, ua);
            check(exact.Version == old && exact.Family == "WebView" && exact.Declared == old && !exact.ToString().Contains("Mozilla"),
                "WebView 优先完整版本，日志不含原始 UA");
            check(plan.Choose(OSType.ANDROID, "Chrome/135.0.0.0").Version == latest &&
                plan.Choose(OSType.ANDROID, "Chrome/135").Version == latest, "精简 UA 取同主版本最高补丁");
            check(plan.Choose(OSType.ANDROID, $"Chrome/{other}").Version == other && settings.KernelVersion == old,
                "多主版本并存且不污染默认配置");
            check(plan.Choose(OSType.IOS, $"CriOS/{other} Safari/605.1").Version == old &&
                  plan.Choose(OSType.IOS, $"Chrome/{other}").Declared == null &&
                  plan.Choose(OSType.ANDROID, "Version/17 Safari/605.1").Version == old, "iOS 和未识别的 UA 走指定默认版本");
            check(plan.Choose(OSType.ANDROID, "Chrome/139.0.0.0") is
                    { Version: latest, Declared: "139.0.0.0", Reason: "最近主版本" } &&
                  plan.Choose(OSType.ANDROID, "Chrome/140").Version == other,
                "仅有 135 和 144 时，139 取 135 最新补丁，140 取 144");
            check(plan.Choose(OSType.ANDROID, "Chrome/120").Version == latest &&
                  plan.Choose(OSType.ANDROID, $"Chrome/{missing}").Version == other,
                "超出可用范围时选最近的边界版本，缺包不参与");
            settings.SkipUnmatchedKernel = true;
            var strict = new KernelSelector(settings, catalog);
            check(new[] { "", "NotChrome/135", "Chrome/135.1.2.3.4", "Chrome/135X", "Version/135 Safari/135", "Chrome/0.0.0.0",
                "CriOS/145.0.1.1" }.All(value => strict.Choose(OSType.ANDROID, value).Version == null),
                "跳过模式仍跳过无法识别、畸形或 iOS UA");
            check(strict.Choose(OSType.ANDROID, "(Linux; Android 13; wv) Chrome/136.0.0.1") is
                    { Version: latest, Family: "WebView" }, "可解析的 WebView 优先就近匹配，不触发跳过");
            const string middle = "140.0.1.1";
            Install(middle);
            var added = new KernelProfile { Version = middle, Enabled = true };
            settings.KernelVersions.Add(added);
            check(new KernelSelector(settings, catalog).Choose(OSType.ANDROID, "Chrome/140").Version == other,
                "未通过当前模式测试的版本不参与匹配");
            added.HeadlessCheck = catalog.Stamp(middle)!;
            var expanded = new KernelSelector(settings, catalog);
            check(expanded.Choose(OSType.ANDROID, "Chrome/139").Version == middle &&
                  strict.Choose(OSType.ANDROID, "Chrome/139").Version == latest,
                "新增 140 后新快照自动调整分界，已有快照不变");
            check(expanded.Choose(OSType.ANDROID, "Chrome/142").Version == other,
                "142 与 140 和 144 等距时选择较高版本 144");
            added.Enabled = false;
            check(new KernelSelector(settings, catalog).Choose(OSType.ANDROID, "Chrome/139").Version == latest,
                "停用 140 后自动重新选择 135");
            settings.KernelVersions[0].Enabled = false;
            settings.SkipUnmatchedKernel = false;
            check(InvalidPlan(), "默认回退不能绕过禁用");
            settings.KernelSelectionMode = KernelSelectionMode.RoundRobin;
            var rr = new KernelSelector(settings, catalog);
            settings.IsHiddenMode = false;
            check(InvalidPlan() && rr.Choose(OSType.ANDROID, "").Hidden, "窗口与隐藏模式分别验证，启动快照隔离设置更改");
            var versions = new string?[1000];
            Parallel.For(0, versions.Length, i => versions[i] = rr.Choose(OSType.ANDROID, ua).Version);
            check(versions.Count(v => v == other) == 500 && versions.Count(v => v == latest) == 500,
                "并发轮询覆盖通过测试的两个版本，排除禁用与未安装版本");
            using var cts = new CancellationTokenSource();
            var args = JObject.Parse("{task:{id:1,url:'https://example.test/'},dev:{dpr:3},os:1,totalPV:4,cacheName:'s1'}");
            args["dev"]!["ua"] = ua;
            args["kernelVersion"] = other;
            var first = TaskConfig.Parse(settings, "a", args, cts);
            args["kernelVersion"] = latest;
            var second = TaskConfig.Parse(settings, "b", args, cts);
            check(first.UserAgent == ua && first.KernelVersion == other && first.TotalPV == 4 &&
                first.UserDataDir.Contains(other) && second.UserDataDir.Contains(latest) && first.CacheDir != second.CacheDir,
                "TaskWorker 保留原始 UA，多 PV 共用内核且目录按版本隔离");
            File.AppendAllText(Path.Combine(root, latest, "chrome.exe"), "change");
            check(catalog.Status(settings.KernelVersions[1], true) == KernelStatus.Untested, "内核文件变化使旧测试失效");
            settings.IsHiddenMode = true;
            settings.KernelVersions[2].HeadlessCheck = "!" + catalog.Stamp(other);
            check(InvalidPlan(), "测试失败或过期后没有候选则禁止启动");
            var restored = JsonConvert.DeserializeObject<AppSettings>(JsonConvert.SerializeObject(settings))!;
            check(restored.KernelSelectionMode == KernelSelectionMode.RoundRobin &&
                settings.KernelVersions.SequenceEqual(restored.KernelVersions), "多版本配置及测试状态保存后可还原");
            var stats = new KernelStatistics();
            Parallel.For(0, 100, i => stats.Record(old, new WorkerExecutionResult(WorkerExecutionStatus.Succeeded) { CompletedPvs = 2 }));
            stats.Record(latest, new WorkerExecutionResult(WorkerExecutionStatus.Canceled));
            stats.Record(old, new WorkerExecutionResult(WorkerExecutionStatus.Failed) { BrowserStopKind = BrowserStopKind.OperationTimedOut });
            stats.Skip();
            check(stats.Get(old) == new KernelTotals(100, 1, 0, 1, 200) && stats.Get(latest).Canceled == 1 && stats.Skipped == 1,
                "并发统计按版本隔离，取消、超时和未匹配独立记录");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
