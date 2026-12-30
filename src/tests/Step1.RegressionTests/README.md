# 第一步回归检查

在 src 目录执行：

```powershell
dotnet run --project tests/Step1.RegressionTests/Step1.RegressionTests.csproj
```

KernelChecks 使用临时目录和模拟内核文件，验证旧配置、安装校验、按 UA 选择、回退和跳过、并发轮询、目录隔离、测试结果失效与分版本统计。实际触屏兼容性请在 MainClient 的“版本管理”中单独测试。

BrowserReportChecks 默认用内存 HTTP 处理器检查任务和主机的实际版本分组、快照提交与补报。可选的真实浏览器检查使用独立用户目录，并在浏览器连接后取消。下面的命令使用本机已有的两个版本，测试启动失败及并发时的实际版本上报，不向正式后台发请求。

```powershell
dotnet run --project tests/Step1.RegressionTests/Step1.RegressionTests.csproj -- --browser-report Build/publish/File/chrome-win/135.0.7049.111/chrome.exe Build/publish/File/chrome-win/144.0.7559.91/chrome.exe
```

无需启动浏览器或连接业务接口。检查设备种子稳定性与身份区分、
会话恢复的单调时钟及重复结算、旧插件结果适配、取消和失败原因映射。

TaskWorker 保留 ExecuteWorkerAsync 元组入口，新增 ExecuteWorkerWithResultAsync。
MainClient 通过 IQTPService 扩展入口调用；实现 IWorkerResultService 的插件提供详细结果，
仅实现旧接口的插件由适配器转换，并为 false 结果提供回退原因。
MainClient 现在直接引用 TaskWorker，调用 TaskWorkerExecutor 创建并执行独立任务对象。
新增检查覆盖执行前取消、参数失败、日志转发与解除订阅、每次执行独立对象以及工厂失败。

取消结果表示调用方取消；代理异常、页面崩溃引起的内部取消仍表示失败。
结果记录不额外发送统计事件，既有业务统计仍由插件事件负责。
