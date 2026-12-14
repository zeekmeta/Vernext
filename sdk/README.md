# Vernext SDK

Vernext 为 .NET 8+ 桌面应用提供全量归档更新。SDK 负责检查、下载、校验和准备，应用选择安装时机。SDK 类库以 `net8.0` 为基线，发布验收覆盖 .NET 8、10、11 的 JIT 单文件与 Native AOT 消费。默认 helper 的目标平台为 Windows x64、Linux x64、macOS arm64 和 macOS x64。采用 MIT 许可。

## 安装与版本

从 NuGet.org 安装。

```shell
dotnet add package Vernext
```

如需固定公开版本，可指定 `--version 8.1.1`。

## 检查更新

```csharp
using System;
using Vernext;

using var updater = UpdateManager.Create(
    new Uri("https://downloads.example.com/my-app/win-x64.json"));
var check = await updater.CheckAsync();
Console.WriteLine(check.Status);
if (check.Update is { } update)
    Console.WriteLine(update.Version);
```

将地址替换为应用的 HTTPS 清单。普通 JSON 清单包含 `version`、`url` 和归档的 `sha256`，相对下载地址以清单地址为基准。

使用 Vernext Server 时，从管理台复制包含服务地址、应用标识和发布公钥的接入配置。使用 .NET DI 时将同一配置交给 `AddVernext`。自建签名清单的归档使用 `url`、`size` 和 `sha256`。

## 安装更新

有可安装候选时调用 `DownloadAndPrepareAsync`。应用完成保存和关闭确认后调用 `CommitAsync(restart)`，收到 `Started` 后正常退出。原生更新器在进程退出后执行安装。从 `8.0.0` 起，可通过 `IUpdateHandoff.CanRestart` 判断准备结果是否支持安装后重启。

需要多实例保护时，在启动业务前获取目录执行器的运行租约并持有到进程退出。`7.0.0` 使用 `AcquireApplicationLock()`，从 `8.0.0` 起可用 `AcquireCurrentApplicationLock()` 保护当前应用的安装目录。macOS 完整替换 `.app` 时，即使选择不重启，归档也必须包含声明主程序的 `Contents/Info.plist` 和对应的可执行常规文件。

Windows 更新器按需释放。Linux 和 macOS 随应用分发原生更新器及签名。完整许可可用 `VernextLicenses.GetText()` 离线读取。包内 macOS 更新器尚未完成 Apple Developer ID 签名及公证，分发时需确认 Gatekeeper 放行条件。

默认下载自动复用缓存、断点续传并淘汰闲置归档。通过同一 `IUpdateManager` 的 `GetDownloadCacheInfoAsync` 和 `ClearDownloadCacheAsync` 查看和清理下载缓存，通过 `GetHistoryAsync` 查询来源提供的发布历史。清理跳过正在使用的文件，准备完成后清空缓存也不会影响安装交接。

完整接入、签名配置、退出协调和文件保留见包内 `docs/SDK-Guide.md`。在 NuGet 页面选择 **Download package**，解压下载的 `.nupkg` 即可阅读。
