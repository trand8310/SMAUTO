# TaskWorker 页面操作与调试

MainClient 直接引用同级 TaskWorker 项目，启动时通过依赖注入创建 TaskWorkerService。旧配置的任务 DLL 选项会被忽略，保存设置时自动移除。部署时仍需随客户端带上构建输出中的 TaskWorker.dll。

## 从信息页管理浏览器版本

打开“信息 → 版本管理”。“刷新版本”合并服务器、本机和已保存的配置。按 Ctrl 或 Shift 可以选择多行，点击“下载所选行”安装缺少的版本。下载范围取决于选中的行，“启用”勾选框用于决定正式任务的候选版本。

**重新下载同一版本**时，先停止正式任务和调试，选中已安装的版本，点击“下载所选行”，确认覆盖。若同时选了缺失版本和已安装版本，选“是”会下载全部选中项，选“否”只下载缺失项，选“取消”则不下载。启动任务时的自动下载仍跳过完整安装。

每个版本单独下载到本机，在临时目录解压，检查 chrome.exe 和同名版本子目录下的 chrome.dll 后再整体替换。旧目录保留在程序目录的 `File/chrome-win/版本号.backup-唯一编号`，每次覆盖都会占用额外磁盘空间。不完整的旧目录保留为 `.incomplete-` 备份。下载或检查失败不会替换对应版本。覆盖成功后，隐藏和窗口模式都需要重新测试才能参与多版本选择。

1. 选择模式、默认版本和 UA 未匹配时的处理方式，勾选要启用的版本，点击“保存配置”。按 UA 和轮询可以在安装或测试前保存。重启客户端后保留选择。直接关闭对话框会放弃尚未保存的选版设置。
2. 启动多版本任务前，在正式使用的显示模式下打开“版本管理”，点击“测试已启用”。测试结论自动保存。窗口会提示当前可用的版本数量或还需要完成的步骤。
3. 启动后可以重新打开版本管理查看本次客户端运行的累计数据。运行中仅可查看。成功率以成功和失败次数之和为分母，取消不计入。超时是单独标记，不能再与执行次数相加。跳过的 UV 不计入某个版本。

| 选择方式 | 生效规则 |
| --- | --- |
| 固定版本 | 兼容旧配置，仅使用 KernelVersion，可在信息页快速更换。缺失时仍会在启动前下载，无须先通过多版本测试。 |
| 按 User-Agent | 读取 Android Chrome 和 WebView 的 Chrome/ 版本，优先匹配完整版本，其次选同主版本的最新可用补丁，再选主版本号差值最小的内核。等距时优先较高主版本。iOS、CriOS、Safari 和无法解析的 UA 按设置回退到默认版本或跳过本次 UV。 |
| 轮询 | 按数字版本从高到低循环。所有消费者共享轮询顺序。 |

只有 135 和 144 可用时，Chrome 主版本 139 及以下选 135，140 及以上选 144。新增并启用通过测试的 140 后，下次启动时 139 会选 140，142 会选 144。无需手动配置区间。即使“UA 未匹配”设为跳过，只要能识别有效的 Chrome 主版本，仍会就近选择。

多版本模式只使用已启用、安装完整且通过当前显示模式测试的内核。使用默认回退时默认版本也要满足这些条件。无可用版本时会阻止启动。兼容性测试使用独立 Android 样本，检查本地列表页触屏跳转和进程退出。测试仅代表该场景，不覆盖 iOS 或线上站点。隐藏模式和窗口模式各自记录结果，chrome.exe 或 chrome.dll 的大小或修改时间变化后需重新测试。

每次启动固定候选集合。取得设备后每个 UV 只选一次，所有 PV 共用此次选择，保持原始 UA。执行日志按 executionId 记录 UA 类型、声明版本、所选版本和原因。配置保存在 appsettings.user.json 的 AppSettings 下，新增 KernelSelectionMode、KernelVersions 和 SkipUnmatchedKernel。

## 实际内核版本上报

连接成功后，WorkerBrowser 从本次 Chromium 进程的主模块读取四段文件版本，连接日志中的 actualBrowser 记录这个值。定制内核的 Playwright 版本值可能跟随设备 UA。版本管理表仍按选中的安装目录统计，便于排查目录和实际程序不一致的情况。

客户端向 `/api_v2/task-status.php` 的 `update_host` 和 `update_task` 发送相同的版本字段。每批按主机或任务分别汇总，示例如下。

```json
{
  "browser": "135.0.7049.111,144.0.7559.91",
  "metrics": { "start": 3, "dsp": 1 },
  "browser_versions": {
    "135.0.7049.111": { "start": 1 },
    "144.0.7559.91": { "start": 1, "dsp": 1 },
    "unknown": { "start": 1 }
  }
}
```

- version 仍表示客户端版本。browser 是本批实际版本的去重字符串，多版本以英文逗号分隔。没有已知版本时为空字符串。
- browser_versions 以完整版本号为键，记录本批的 start、dsp 和 click 增量，零值省略。旧 metrics 已包含这些计数，服务端不能再把明细累加到总数里。
- 连接尝试结束后计一次 start。启动失败或无法读取文件版本时归入 unknown。页面调试和兼容性测试不产生正式统计。
- 服务端如需展示版本明细，需要解析并保存 browser_versions，并确保 browser 可容纳多版本字符串。当前仓库未包含该 PHP 接口的实现。

## 从客户端调试

在 MainClient 中打开“页面调试”。首次使用可直接选“仅匹配策略”，输入地址并点击“匹配策略”。需要启动浏览器时，请先停止正式任务，在“页面调试”的“调试内核”下拉框中选择已安装的版本。调试选项独立于正式任务，可以测试尚未启用的版本。

| 模式 | 行为 |
| --- | --- |
| 仅匹配策略 | 使用正式策略注册顺序解析地址，不启动浏览器。未知站点显示 DefaultLandingPageStrategy。 |
| 仅打开地址 | 使用独立 Android 测试配置直连输入的 HTTP 或 HTTPS 地址，等待页面就绪并保留窗口，不执行站点策略。地址可能进入日志，请勿填写敏感链接。 |
| 单站策略（本地） | 选择爱采购或 1688，从本地模拟列表页进入策略，检查是否到达本地详情页。 |
| 完整流程（本地） | 使用相同的模拟站点，从入口开始，检查列表、详情和停留。跳过正式统计查询、推荐词及业务表单。 |

本地模式忽略地址栏。浏览器请求由 FlowFixture 在导航前拦截，日志会显示模拟页面所使用的站点地址。调试使用独立 provider、任务对象和目录，沿用全局运行时的并发及回收机制。保留时间可以设为 0，浏览器总时限仍受 IpTtl 约束。“停止调试”和关闭主窗体会取消本次执行。通过调试编号关联 logs/browser-lifecycle，动作明细位置由窗口输出。

“信息”页原有的“测试模式”仍按原任务参数打开入口后等待 155 秒。它与这个独立调试入口用途不同，原任务事件和结算路径保留。

## 代码入口

| 路径 | 用途 |
| --- | --- |
| TaskWorkerService.cs、TaskWorkerService.Compatibility.cs | 保留事件、结果、旧元组、原有操作方法和诊断工具入口。 |
| Models/TaskConfig.cs | 解析任务参数、停留时间、设备和内核配置。 |
| Browser/WorkerBrowser.cs、ChromiumArgsBuilder.cs、PageLifecycle.cs | 获取和归还租约，构建启动参数，初始化页面并处理网络、下载、弹窗和故障。 |
| Workflow/VisitWorkflow.cs | 按轮执行 RunVisitAsync、ProcessEntryAsync 和 FinishVisitAsync。 |
| Workflow/EntryPageHandler.cs、SearchPageHandler.cs、StayPageHandler.cs | 分别负责入口、搜索结果和停留。详情处理独立于首次落地页分派，按当前页面判断。 |
| Models/WorkerRunContext.cs、VisitContext.cs | 执行级资源及累计统计与每轮状态分开。入口前重置 Visit，已确认就绪的访问最多结算一次。 |
| PageActions/PageOperator.cs | 统一定位、等待、浏览、移动、文本、导航、日志和可选动作。继续复用 PageActionExecutor、WorkerTouch 和 HumanTouchP3。 |
| LandingPolicy/ | 网站策略。1688 列表、推荐词、详情及弹层在 Ali1688 子目录。 |
| Diagnostics/ | 独立页面调试参数、模拟页面和结果检查。正式任务 JSON 无法选择此入口。 |

## 新增站点策略

实现 ILandingPageStrategy，在 LandingPageStrategyDispatcher.CreateDefault 中按优先级放到默认策略之前。用 Uri.Host 判断站点。每次只分派首个匹配的策略。需要额外服务时由构造函数传入，避免持有整个主任务。

下面的例子用于本地测试页，展示如何读取可见状态和记录日志。

~~~csharp
public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
{
    var op = ctx.Operator;
    var title = op.Locator("[data-test-title]").First;
    token.ThrowIfCancellationRequested();
    if (await op.IsVisibleAsync(title))
        op.Log("测试页标题已显示");
    return FlowControl.Continue;
}
~~~

跨页面操作要重新读取当前绑定。移动后检查 Ready，导航及下载检查 ClickResult。单纯可见不保证可点击。输入结果不确定时不重放。可选操作通过 OptionalAsync 处理局部失败，执行取消继续向上传播。

DispatchWithResultAsync 的 Status 描述策略执行情况，LastClick 记录本次策略最后一次经 PageOperator.ClickAsync 返回的结果，Flow 负责下一步。Completed 仅表示策略正常返回，不能作为页面命中或访问成功的依据。正式流程仍通过 WorkerExecutionResult 汇总。
