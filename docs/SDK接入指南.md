# Vernext SDK 接入指南

SDK 面向 .NET 8+。普通应用可直接使用 `UpdateManager.Create`，使用依赖注入的应用可注册 `AddVernext`。两种入口使用相同的默认实现和更新流程。

- [更新流程](#更新流程)
- [选择更新来源](#选择更新来源)
- [使用依赖注入](#使用依赖注入)
- [安装与退出交接](#安装与退出交接)
- [下载缓存与历史查询](#下载缓存与历史查询)
- [目录执行器配置](#目录执行器配置)
- [自定义组件与鉴权](#自定义组件与鉴权)
- [分发与升级](#分发与升级)

## 更新流程

发布者为各平台打包完整的新版应用，通过 Vernext Server 发布，或托管归档及更新清单。终端检查的是应用版本，运行时下载的是应用归档。

```mermaid
flowchart TD
    release["发布新版应用归档和清单"]
    check["旧版运行中 · CheckAsync 查版本"]
    prepare["DownloadAndPrepareAsync 下载、校验、暂存"]
    confirm["用户确认，应用完成业务保存"]
    handoff["CommitAsync 返回 Started，应用正常退出"]
    install["helper 等待旧进程退出，加锁并安装"]
    restart["安装成功后按本次选择重启"]
    release --> check
    check -->|有可安装候选| prepare
    prepare --> confirm --> handoff --> install --> restart
```

`DownloadAndPrepareAsync` 返回后，用户可继续使用旧版。所有可能否决退出的步骤都应在提交前完成。收到 `Started` 时，更新器已接管，文件替换仍在等待应用退出。参见[安装与退出交接](#安装与退出交接)。

## 选择更新来源

### 普通 JSON 清单

普通文件与返回相同 JSON 的 API 都使用一个显式地址。`size` 和 `notes` 可以省略。

```json
{"version":"2.0.0","url":"MyApp.zip","sha256":"<归档的 SHA-256>","size":123456,"notes":"更新说明"}
```

```csharp
using Vernext;

using var updater = UpdateManager.Create(
    new Uri("https://downloads.example.com/my-app/win-x64.json"));
var result = await updater.CheckAsync();
```

普通和签名清单的 `url` 都接受完整 HTTP/HTTPS 地址或相对地址。相对地址以 SDK 发起检查的清单 URL 为基准。完整地址可以指向 CDN，并携带查询参数和百分号编码。普通 JSON 由部署和传输建立信任。HTTPS 认证服务端并保护传输。普通 HTTP 适用于本机或明确受信的内网。SHA-256 校验归档与清单一致。

### Vernext Server 与显式签名清单

从 Server 管理台复制接入配置，把发布公钥通过可信的构建或部署配置传给应用。SDK 根据服务地址、应用、渠道和 RID 组合检查地址。

```csharp
var options = new UpdateOptions
{
    ServiceAddress = new Uri("https://updates.example.com/"),
    ApplicationId = "my-app",
    PublicKeyPem = publicKeyPem
};
using var updater = UpdateManager.Create(options);
```

自托管的签名清单使用 `UpdateManager.Create(updateUrl, options)`，在 `options` 中设置 `ApplicationId` 与 `PublicKeyPem`。`UpdateOptions` 的渠道默认为 `stable`，RID 默认为当前进程，两项均可覆盖。直接构造 `JsonUpdateChecker` 时传入完整目标身份。直接创建与 DI 解析使用同一套校验规则，来源冲突、身份缺项和公钥格式错误会抛出 `UpdateSourceConfigurationException`。

公钥格式为命名 ECDSA P-256 的 `PUBLIC KEY` PEM。SDK 验证封装响应中的签名，再核对 `appId`、`channel` 和 `rid`。签名来源的 payload 必须包含 `latest`，验签通过的 `latest: null` 表示该目标暂无发布。有发布时，`latest.artifact` 提供 `url`、正数 `size` 和 `sha256`。自托管源可用 `UpdateManifestCodec.Sign` 生成响应。

缺少必需字段和签名来源的 HTTP 204 均报告失败。普通 JSON 的 HTTP 204 表示暂无发布。签名检查可经 HTTPS 或受信网络的 HTTP 传输。

### 检查结果、渠道与历史

`updater.CurrentVersion` 是实际用于比较的版本。SDK 优先使用 `UpdateOptions.CurrentVersion`，其次使用入口程序集的 `AssemblyInformationalVersion`，然后使用程序集版本。无法确定版本时报告失败。默认比较接受 2～4 段数字和 SemVer 预发布规则，构建元数据不影响优先级。界面可以直接读取 `CurrentVersion`。

`UpdateCheckResult.Status` 区分 `NoRelease`、`Current`、`UpdateAvailable`、`InstalledNewer`。`Latest` 保存最新发布，`Update` 只在有符合要求的可安装版本时提供候选。标准服务提供签名的 `MinimumSupportedVersion`，SDK 比较出 `IsRequired` 和 `LatestIsSupported`。应用或框架适配按业务规则呈现并处理更新要求。

`JsonUpdateChecker.FromService(options, httpClient)` 提供 `GetChannelsAsync()` 和 `SelectChannel(channel)`。结束当前检查和准备后再选择渠道，并协调已准备材料和用户偏好。切换后沿用受信公钥，并按新渠道核对签名身份。应用通过 `IUpdateManager.GetHistoryAsync(offset)` 查询发布历史，具体契约见[下载缓存与历史查询](#下载缓存与历史查询)。显式清单来源的更新信息由其地址指定。

## 使用依赖注入

向应用现有的服务集合注册并注入 `IUpdateManager`。普通或签名清单使用 `AddVernext(updateUrl, options)`。标准服务使用 `AddVernext(options)`。

```csharp
using Microsoft.Extensions.DependencyInjection;
using Vernext;

services.AddVernext(updateUrl);
services.AddSingleton<MainViewModel>();

public sealed class MainViewModel(IUpdateManager updater)
{
    public string CurrentVersion => updater.CurrentVersion;
    public Task<UpdateCheckResult> CheckAsync(CancellationToken ct)
        => updater.CheckAsync(ct);
}
```

`IUpdateManager` 与默认组件注册为单例，组件使用 `TryAddSingleton` 补齐。已有注册会保留，后续同接口注册按标准 DI 的单服务解析顺序生效。单独注册的 `UpdateOptions` 实例或工厂也遵循该规则。默认检查器在解析时读取最终配置。选用自定义检查器时直接使用其配置和契约。注册和创建管理器不会访问网络、启动 helper 或取得运行锁。仅检查更新可省略安装配置。

## 安装与退出交接

以下代码用于一次用户安装操作。`pendingUpdate` 是窗口或退出协调器持有的 `IUpdateHandoff?` 字段。确认、保存、错误展示和退出调用由应用实现。

```csharp
if (pendingUpdate is null)
{
    var candidate = (await updater.CheckAsync(ct)).Update;
    if (candidate is null || !await ConfirmUpdateAsync(candidate))
        return;

    pendingUpdate = await updater.DownloadAndPrepareAsync(candidate, progress, ct);
}

var restart = pendingUpdate.CanRestart;
if (!await PrepareToExitAsync(ct))
    return;

await using (var handoff = pendingUpdate)
{
    pendingUpdate = null;
    var result = await handoff.CommitAsync(restart, cancellationToken: ct);
    if (result.Status == UpdateResultStatus.Started)
        ExitApplication();
    else
        ShowUpdateError(result);
}
```

准备阶段可以用 `IProgress<UpdateProgress>` 展示进度，并用 `CancellationToken` 取消。默认执行器在应用运行时准备独立的交接对象，安装在应用退出后开始。关闭被否决或保存失败时保留交接对象，下次可继续退出和提交。明确放弃准备时调用 `CancelAsync` 或异步释放。应用应让所有可否决步骤先完成，再在进程仍存活且能等待异步结果时提交。`Started` 表示 helper 已接手并等待退出，随后应用正常退出。

`IUpdateHandoff.CanRestart` 表示这份准备结果是否接受重启请求。入口和参数在准备时确定，界面可据此提供安装后重启或保持退出的操作。`restart` 在提交时选择本次行为。请求重启但没有入口时，默认执行器在接管前拒绝，同一份材料仍可提交不重启。提交后由 helper 持有安装与恢复所需材料，释放交接对象或取消等待不会撤销交接。

交接对象独立于管理器、容器和原始下载文件。SDK 管理技术资源及安装事务，应用或框架适配协调更新交互、业务保存和退出。待安装状态由应用会话中的持有者管理。

## 下载缓存与历史查询

默认下载器按候选的 SHA-256 复用完整归档；部分下载使用 HTTP Range 续传，同一地址有强 ETag 时发送 If-Range。服务器返回完整的 `200` 响应时覆盖旧内容，只有范围匹配的 `206` 才追加。取消、断网或进程退出留下的部分内容可在下次下载继续使用；完整内容仍经过验证器。地址或临时下载令牌变化不会改变归档身份，续传记录不保存完整 URL。

管理器发现复用的旧缓存长度或 SHA-256 不符时，删除坏内容并从头获取一次；新响应仍不匹配则失败。网络错误、取消和安装准备失败按原始结果报告。自定义验证器通过 `UpdateFileIntegrityException` 表达已经确认的内容不符，其他错误不触发坏缓存重取。没有预期 SHA-256 的自定义候选使用临时文件，不跨操作复用。

正常更新仍只需调用 `DownloadAndPrepareAsync`。缓存维护在下载前及文件使用结束后自动执行：默认最多保留 4 GiB 闲置归档，七天未使用的条目过期，超过预算时先删除最久未使用的条目。没有后台计时器；统计不会触发清理。预算不限制正在使用的归档，合法下载仍由 `MaxDownloadBytes` 限制。

默认位置是当前用户的系统缓存目录下 `Vernext/<应用路径摘要>/downloads`：Windows 使用 LocalApplicationData，Linux 使用绝对的 XDG_CACHE_HOME 或 `~/.cache`，macOS 使用 `~/Library/Caches`。可通过 `DownloadDirectory` 覆盖。默认按应用基目录隔离，同一应用的渠道共享按内容区分的缓存。

默认缓存把协调文件放在 `locks/`，把归档内容放在 `entries/`。每个 SHA-256 摘要对应一把稳定的跨进程文件锁，持有范围覆盖下载、校验和准备。清理只删除 SDK 认领且当前未占用的 `entries` 内容，锁文件会保留以便后续操作继续使用同一个锁对象。进程异常退出后操作系统释放锁，下一次获取会按实际文件长度和记录重新判断是否续传。

| 调用 | 适合调用的时机 | 返回含义 |
| --- | --- | --- |
| `GetDownloadCacheInfoAsync(ct)` | 打开设置页或刷新缓存占用时 | `TotalBytes` 含完整与部分归档，`InUseBytes` 是在用量，`ReclaimableBytes` 是当时的闲置量 |
| `ClearDownloadCacheAsync(ct)` | 用户点击“清理下载缓存”时 | `DeletedBytes` 是实际删除量，`SkippedFiles` 是在用跳过数，`Errors` 保留逐项失败 |
| `GetHistoryAsync(offset, ct)` | 打开版本历史及加载下一页时 | `Items` 为展示记录，`NextOffset` 为空表示结束 |

三项能力都从同一个 `IUpdateManager` 调用。`null` 表示所选来源或下载组件不支持；零字节或空列表表示支持但暂无内容；请求、目录访问等操作失败会抛出异常，不能作为“不支持”处理。显式清理中的逐项删除失败在 `Errors` 中返回，自动淘汰失败只记录诊断，不覆盖更新结果。

```csharp
var cache = await updater.GetDownloadCacheInfoAsync(ct);
// 用户主动清理时调用；按实际返回的删除量、跳过数和错误更新界面。
var cleared = await updater.ClearDownloadCacheAsync(ct);
var page = await updater.GetHistoryAsync(cancellationToken: ct);
```

缓存统计和清理允许与下载、校验、准备并发。正在使用的条目通过跨进程使用权保护，清理会跳过它，不取消正在进行的更新。释放管理器前结束其正在执行的操作。

```mermaid
flowchart LR
    download[下载或续传] --> verify[完整校验] --> prepare[准备安装材料]
    prepare --> release[释放缓存使用权]
    release --> idle[闲置归档可清理]
    prepare --> handoff[独立 handoff]
    handoff --> commit[退出交接与安装]
```

清理下载缓存只删除下载器识别并拥有的归档，不删除安装暂存、备份、helper、已安装版本或服务端发布归档。准备完成后清空缓存不会撤销 handoff。安装材料继续由执行器和 helper 按事务状态收尾。

标准服务历史按当前渠道和 RID 每页最多返回 10 条，检查器先核对响应身份再转换为通用 `UpdateHistory`。通用记录包含版本、可选发布时间、说明和归档大小，不要求自有来源填写 `AppId`、`Channel` 或 `Rid`。普通静态清单只描述最新版，默认不支持历史。历史用于展示，安装候选仍来自检查结果。

自定义 `IUpdateChecker` 可按需实现历史查询；自定义 `IUpdateFileProvider` 可按需实现缓存统计和清理，未实现的方法默认返回 `null`。提供缓存文件时使用 `UpdateFile.FromCache(path, owner, reused)` 转交稳定内容的使用权：持有期间写入和清理必须互斥，释放 `UpdateFile` 后再允许回收；明确的完整性失败可能删除该文件。普通已有文件仍使用 `FromFile`，由管理器在校验前固定内容。

## 目录执行器配置

| 选项 | 用途 |
| --- | --- |
| `PreservePaths` | 保留包内同名本地内容，例如 `["appsettings.local.json", "data/"]` |
| `RestartArguments` | 重启时传入应用参数，默认不转发当前命令行 |
| `TargetDirectory` | 覆盖默认安装目录。Windows、Linux 默认使用应用基目录，macOS 使用完整 `.app` |
| `RestartEntryPoint` | 覆盖重启入口，使用相对于归档根目录的路径 |
| `DownloadDirectory` / `MaxDownloadBytes` | 下载缓存位置及单个归档传输上限，默认上限为 4 GiB |
| `MaxCacheBytes` / `CacheRetention` | 闲置缓存预算与保留期，默认 4 GiB、七天；预算为零时使用结束后不保留 |
| `CurrentVersion` / `Channel` / `RuntimeIdentifier` | 覆盖默认版本、渠道或目标平台 |

`UpdateManager.Create`、`AddVernext` 和直接创建的 `DirectoryUpdateExecutor` 都接受 `UpdateOptions`。集合型配置在创建或注册时复制，单独注册的选项在组件解析时读取。自定义组件使用自身的配置。

直接启动包内的可执行文件时，SDK 可从当前进程推导重启入口。通过 `dotnet DesktopApp.dll` 启动时，SDK 仍按默认规则定位安装目录。若更新包带有 `DesktopApp.exe`，设置 `RestartEntryPoint = "DesktopApp.exe"` 即可在安装后重启。没有可用入口时，可用 `CommitAsync(false)` 在退出后安装，下次按原方式启动新版。

### 文件保留与恢复

普通目录按归档中的文件新增或替换，保留包外内容。`PreservePaths` 命中已有本地文件时保留原内容，本地文件缺失时可从包初始化。保留路径相对于安装根目录，使用 `/` 分隔，目录规则覆盖后代。普通安装根的 `.vernext/` 由执行器管理，归档不能写入。macOS 整体替换 `.app`，业务数据存放在 bundle 外。

默认下载归档按上述缓存规则保留，准备完成后释放其使用权，安装使用已校验的暂存文件。安装成功时 helper 清理备份和暂存。下次准备新更新时，SDK 先处理遗留事务，再回收成功操作的编号目录及其中的 helper 和签名。

安装失败时 helper 尝试回滚，保留结果与日志供排查。未完成的替换保留备份和本次匹配的 helper。若主程序无法启动，可由部署人员使用保留的 helper 从外部恢复。若只是启动新版失败，安装结果保留，可手动启动新版。

### 展开限额与 helper

下载限额与展开限额分别计算，默认均为 4 GiB。安装选项按需覆盖。

| `UpdateOptions` | 默认值与范围 |
| --- | --- |
| `MaxExpandedBytes` | 4 GiB，大于零 |
| `MaxArchiveEntries` | 100,000，范围 1～100,000，包含文件、目录及支持的链接 |
| `ParentExitTimeout` | 五分钟，大于零且不超过五分钟 |
| `HelperPath` | 默认使用随 SDK 交付的 helper。指定自备路径时仍须提供匹配的可信签名 |

默认目录执行器从归档内容识别 ZIP 和 tar.gz。归档解析另有固定元数据限额。tar.gz 单个 PAX/GNU 扩展头上限为 1 MiB，累计上限为 16 MiB。ZIP 中央目录与 ZIP64 可变扩展区共用 16 MiB 预算。调整展开限额或条目数不会放宽这些限额。

```csharp
using Vernext;

var options = new UpdateOptions
{
    MaxExpandedBytes = 8L * 1024 * 1024 * 1024
};
using var updater = UpdateManager.Create(updateUrl, options);
```

使用 DI 时，可将同一份配置传给 `services.AddVernext(updateUrl, options)`。macOS 如需显式指定安装目标和入口，分别使用完整 `.app` 路径和 `Contents/MacOS/<程序名>`。

### 多实例运行租约

默认 helper 等待发起进程退出，并独占安装目标。还需保护其他运行实例时，每个实例在业务开始前取得共享租约，并持有到进程退出。自更新使用 `AcquireCurrentApplicationLock()`，它拒绝其他安装目录。macOS 应用位于 `.app` 外且未指定目标时返回 `null`，此时可继续检查更新。专门管理其他安装目录的工具可用 `AcquireApplicationLock()` 取得指定目标的租约。

```csharp
using Vernext.Directory;

var executor = new DirectoryUpdateExecutor(options);
using var running = executor.AcquireCurrentApplicationLock();
using var updater = UpdateManager.Create(updateUrl, options, executor: executor);
// 进入应用主循环。running 为 null 时仅检查；持有租约直到退出及必要清理结束。
```

使用 DI 时从容器解析同一个 `DirectoryUpdateExecutor`，在入口持有租约，业务类仍注入 `IUpdateManager`。取得租约会在事务根打开或创建 `install.lock`。访问错误、锁冲突及未完成的文件替换会报告失败，恢复与清理由准备流程处理。框架需要覆盖进程退出回调时，可持有租约的强引用并由操作系统在进程结束时关闭句柄。

## 自定义组件与鉴权

| 契约 | 默认实现 | 职责 |
| --- | --- | --- |
| `IUpdateChecker` | `JsonUpdateChecker` | 读取、认证发布信息并选择最终候选 |
| `IUpdateFileProvider` | `UpdateFileDownloader` | 获取归档并转交文件所有权 |
| `IUpdateFileVerifier` | `Sha256Verifier` | 校验 SHA-256 和可选长度 |
| `IUpdateExecutor` | `DirectoryUpdateExecutor` | 准备独立的 `IUpdateHandoff`，维护安装与恢复 |

替换步骤时复用同一个 `UpdateManager`。例如已有企业 API，可将检查器作为 `UpdateManager.Create(companyChecker)` 的参数，或通过 `services.AddVernext()` 和 `services.AddSingleton<IUpdateChecker, CompanyUpdateChecker>()` 注册。检查器返回完整 `UpdateCheckResult`，其中 `Update` 是其选定的可安装候选。管理器直接使用检查结果。若只定制版本排序，可向 `JsonUpdateChecker` 传入 `IComparer<string>`。

鉴权、代理和令牌刷新使用应用配置的标准 `HttpClient`。

```csharp
using var checker = new JsonUpdateChecker(updateUrl, checkHttpClient);
using var downloader = new UpdateFileDownloader(downloadHttpClient);
using var updater = UpdateManager.Create(checker, fileProvider: downloader);
```

在 DI 注册工厂中也可从 `IHttpClientFactory` 取得已配置的命名客户端。检查与下载使用独立客户端，可分别配置凭据。

`Create` 创建的默认组件由管理器释放，传入的外部组件和借用的 `HttpClient` 由原持有者释放，DI 创建的组件由容器释放。下载器失败或取消时自行清理，成功返回的 `UpdateFile` 由管理器在准备完成后释放，执行器交接对象独立持有后续资源。

## 分发与升级

从 5.x 升级到 6.0 时，请从打包流程移除 `vernext-update.json` 删除清单。Windows 和 Linux 会保留归档未包含的文件，应用可自行清理废弃插件。普通安装根的 `.vernext/` 留给更新器使用。

| 平台 | 应用发布时的 helper 与签名 | 准备安装时的事务副本 |
| --- | --- | --- |
| Windows x64 | 内嵌在 `Vernext.dll` 中，单文件和 Native AOT 随主程序交付 | 提取到安装根的 `.vernext/<操作编号>/` |
| Linux x64 | 两个文件均随应用放在程序旁 | 复制到安装根的 `.vernext/<操作编号>/` |
| macOS arm64 / x64 | helper 位于 `.app/Contents/MacOS/`，直接发布到此目录时签名自动放入 `.app/Contents/Resources/` | 复制到与 `App.app` 同级的 `.App.app.vernext-update/<操作编号>/` |

SDK 在启动准备、安装或恢复进程前验证要运行的 helper。仅查版本不会创建事务目录。一次更新由发起它的已安装应用所使用的 SDK 执行，新版应用在后续更新中使用自己随附的 SDK。

各平台均可用 `VernextLicenses.GetText()` 离线读取本版本的完整许可声明，用于展示或复制。新发布物无需额外的 Vernext 许可文件。

平台签名需在生成对应 Vernext `.sig` 前完成。当前包内 macOS helper 尚未完成 Apple Developer ID 签名及公证，互联网下载的应用可能被 Gatekeeper 拦截。需要正式公证时，先使用完成 Developer ID 签名并带匹配 Vernext `.sig` 的 helper 资产，然后签名和公证完整应用。
