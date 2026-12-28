# TaskWorker 页面操作与调试

MainClient 直接引用同级 TaskWorker 项目，启动时通过依赖注入创建 TaskWorkerService。旧配置的任务 DLL 选项会被忽略，保存设置时自动移除。部署时仍需随客户端带上构建输出中的 TaskWorker.dll。

## 从客户端调试

在 MainClient 中打开“页面调试”。首次使用可直接选“仅匹配策略”，输入地址并点击“匹配策略”。需要启动浏览器时，请先停止正式任务，并在“信息”页选好已安装的内核。程序在自身目录的 File/chrome-win/版本号 下查找 chrome.exe。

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
