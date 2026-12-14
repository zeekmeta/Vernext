# Avalonia 桌面更新示例

这个项目通过一个 `Vernext` NuGet 包接入更新，使用 Avalonia 12.1.2。工程属性 `VernextSampleTargetFramework` 默认是 `net8.0`，也可选择 `net10.0` 或 `net11.0`。示例直接创建 `UpdateManager`。窗口代码负责界面、保存示例配置和正常退出，SDK 负责下载、验证、准备、helper 交接、文件更新与恢复。

## 运行

当前示例使用 `CommitAsync(bool restart, CancellationToken)`，从根 `Directory.Build.props` 的 `VernextConsumerVersion` 读取默认包版本，当前为 NuGet.org 的 `8.1.1`。仓库根目录使用 PowerShell 7。

```powershell
./eng/Run-AvaloniaDemo.ps1
```

需要验证尚未发布的 SDK 时，再指定 `-PackageVersion '<候选版本>'` 和 `-PackageSource '<本轮 packages 目录>'`。

脚本将同一个示例发布为应用版本 `1.0.0` 和 `2.0.0`。helper 与签名由指定 NuGet 自动交付，不构建 SDK 或 Rust，也不生成测试密钥。更新包、本地 HTTP 源、安装与业务数据均在 `artifacts/avalonia-demo/<本次标识>/`，不操作真实应用目录或个人配置。

每轮、每个版本分别使用自己的构建中间目录，归档前核对最终入口版本。安装成功后如果运行的仍是旧版本，演练立即失败退出，不再次发起更新。

仓库演练使用 .NET 11 SDK 和 PowerShell 7，NuGet 源中需包含 NuGet.org。Native AOT 还需要本机编译工具链。`-OldTfm` 指定旧版框架（默认 `net8.0`），`-NewTfm` 指定新版框架（默认与旧版相同）。JIT 默认发布为自包含单文件，传 `-MultiFile` 使用多文件自包含，传 `-Aot` 使用 Native AOT。`-MultiFile` 与 `-Aot` 互斥。

1. 点击“检查更新”，确认显示 `2.0.0`。
2. 点击“下载并准备”，SDK 根据检查结果获取、校验并准备同一个归档。
3. 修改“本地配置”。可取消准备，也可在退出确认中选择取消，应用保持运行。
4. 选择“安装后重新启动”，点击“安装更新”，同意保存后正常退出。勾选时新版窗口自动打开并显示 `2.0.0`；取消勾选则安装完成后保持退出。本地配置与日志保留；普通目录保留包外的 `obsolete.txt`，macOS 通过完整 bundle 替换移除旧资源。
5. 完成后退出应用，在脚本终端按 Enter 停止本地源；应用不读取或显示上次更新结果。

“关闭窗口时隐藏到托盘”只影响普通关闭；“安装更新”和托盘“退出应用”都走真正的正常退出。关闭被否决或保存失败时仍保留准备结果，可以重新选择是否重启后再提交。界面没有模拟下载或安装百分比。

检查、准备和业务保存失败时，窗口显示中文提示，详情写入示例数据目录的 `logs/sample.log`，可由“查看日志”打开。演练使用 `--data` 指定隔离数据目录；普通 macOS 接入默认使用当前用户的 `Vernext.Avalonia` 本地应用数据目录。安装诊断由 helper 保存，不要求普通业务接入历史报告。

## 验证与复用候选包

```powershell
# 先运行 ./eng/Verify-Packages.ps1 生成并验收本机候选，已有候选时直接复用。
# 真实窗口、双实例、两版本升级和截图；成功后演练窗口正常退出。
./eng/Run-AvaloniaDemo.ps1 -Verify `
    -PackageVersion '<report.json 中的 PackageVersion>' `
    -PackageSource '<本轮 packages 目录>'

# 同样的候选参数再加 -Aot，验证 Native AOT 消费。

# 从 .NET 8 多文件自包含应用升级到 .NET 11。
./eng/Run-AvaloniaDemo.ps1 -Verify -OldTfm net8.0 -NewTfm net11.0 -MultiFile `
    -PackageVersion '<候选版本>' -PackageSource '<本轮 packages 目录>'
```

自动演练启动真实桌面窗口，在 UI 线程调用同一处理方法，并自动响应真实确认窗口；不是模拟点击的人工验收。覆盖准备取消、普通退出与更新退出否决、否决后切换重启选择并复用准备结果、业务保存失败、窗口隐藏到托盘、第二个实例阻止安装、释放实例后重试、HTTP 下载、配置和日志保留、包外文件处理及重启。最终提交选择重启；不重启的实际安装由 SDK 包消费探针验证。只有验证驱动读取本轮指定事务以断言结果。`report.json`、`prepared.png`、`updated.png` 留在本次目录。它不代表其他 UI 框架或所有托盘菜单组合都通过。

Windows x64 的 `eng/Verify-Publishing.ps1` 通过 Publisher 和 Server 验证完整签名更新链路，同样接受 `-OldTfm`、`-NewTfm`、`-MultiFile` 和 `-Aot`。通过 `-PackageVersion` 指定与待测 Server 匹配的 SDK 包，本地候选另传 `-PackageSource`。静态来源演练会在更新后再次检查。

示例仅指定 `--feed <地址>` 时使用普通静态 JSON。传入 `--app`、`--public-key` 或 `--channel` 会选择签名服务接入，此时地址为 Server 基地址，SDK 要求应用标识和公钥。当前配套服务版本为 Server `0.4.0` 预发布版。渠道默认 stable。签名接入使用通过可信方式取得的命名 P-256 `PUBLIC KEY` PEM。检查和下载使用匿名接口。真实应用可直接在代码中配置相同的 `UpdateOptions`。

项目通过 NuGet 消费 SDK，不加入 SDK 源码解决方案。构建时需能从配置的 NuGet 源还原指定版本。也可以通过下面的参数指定候选版本和对应的包目录。

```powershell
dotnet build samples/Vernext.Avalonia -c Release

# 候选包验证：
dotnet build samples/Vernext.Avalonia -c Release `
    -p:VernextSampleTargetFramework=net11.0 `
    -p:VernextSampleVersion='<候选版本>' `
    -p:RestoreAdditionalProjectSources='<packages 目录>'
```

## 接入位置

- `MainWindow.axaml.cs`：静态 JSON 使用 `UpdateManager.Create(updateUrl)`，Server 使用 `Create(UpdateOptions)`；两者复用检查和下载准备，编辑地址后重建管理器。为演练多实例保护，窗口在读取业务文件前调用 `AcquireApplicationLock()` 并持有租约到正常退出，不接入启动恢复或历史查询。
- `App.cs`：窗口和应用正常退出的生命周期。
- `DesktopVerification.cs`：仅验收使用的真实升级驱动，通过隔离证据目录的 `operation.txt` 观察本轮指定事务，不属于产品 API 或应用接入步骤。

应用已有 API 时实现 `IUpdateChecker`，返回 `UpdateCheckResult`，其中 `Update` 提供允许安装的候选；自有获取方式实现 `IUpdateFileProvider`。通过 `Create` 传入实例或向 DI 注册，其余流程不变。单纯鉴权使用默认组件与配置过的 `HttpClient`，无需复制下载逻辑。完整接入见 [SDK 接入指南](../../docs/SDK接入指南.md)。

准备完成后显示“已准备好”，安装按钮将勾选值传给 `CommitAsync(restart, token)`，返回 `Started` 才调用 Avalonia 的正常退出；它表示已接受交接，不表示安装成功。SDK 不负责退出，示例不需要额外生命周期接口。普通应用不必读取、消费或展示历史结果。

普通退出和更新退出共用窗口的 `ExitAsync`：先确认并保存业务，再放弃准备结果或转交提交作用域。两种退出被否决时均保留准备结果；提交失败后释放本次句柄并允许重新准备。示例在 UI 循环仍运行时等待交接，是独立应用的一种接法，不要求其他框架采用相同退出顺序。

## 平台范围

启动脚本支持 Windows x64、macOS arm64 和 macOS x64。使用自建私有 NuGet 源发布的 `8.1.0`，Windows x64 已通过多文件自包含应用从 .NET 8 到 .NET 11 的安装与重启，保留了配置和日志。macOS 两种架构均已通过 Native AOT `.app` 从 .NET 8 到 .NET 11 的升级和签名复核。Linux x64 已验证无界面升级，桌面组合尚未验收。详见 [8.1.0 验收记录](../../docs/验证记录.md#2026-12-12-vernext-810)。

macOS 脚本建立完整 `.app`，SDK 默认推导 bundle 根与重启入口，不传 `--target` 或 `--entry`。配置和日志放在 bundle 外，不使用 `PreservePaths`。直接发布到 `Contents/MacOS/` 后 SDK 自动将签名放入 `Resources/`；脚本将调试符号留在 bundle 外、对应用及原生库执行本地 ad-hoc 签名，再验证升级后的完整签名。已带 Vernext `.sig` 的 helper 不重签。

本地 ad-hoc 验证不代表 Developer ID、Hardened Runtime、公证或 Gatekeeper 的网络下载分发验收；这些仍需正式凭据和独立发行验证。历史 NuGet `1.0.0`、此前 C# 候选与当前包的证据分别记录，不能互相替代。

macOS 桌面演练需要唤醒的显示会话。本机显示休眠时曾在进入更新流程前触发 Avalonia 原生 RenderTimer 错误 `-6661`；唤醒后同一候选的 JIT/AOT 演练通过。长时间无人值守验证可用系统 `caffeinate -du` 临时包裹命令，不修改应用渲染配置或系统长期电源设置。
