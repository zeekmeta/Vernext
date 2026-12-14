# Vernext Publisher

[下载 Publisher 0.3.1 预发布版](https://github.com/zeekmeta/Vernext/releases/tag/apps-v0.3.1)。Windows x64 请下载 `Vernext.Publisher.0.3.1.win-x64.zip`。运行要求见 [0.3.1 说明](../docs/releases/apps-0.3.1.md)，历史下载见 [0.3.0 发行说明](../docs/releases/apps-0.3.0.md)。

Windows x64 .NET 11 WPF 自包含单文件发布工具，要求 CPU 支持 `x86-64-v2`。在本机调用项目自身的构建流程并打包，通过 Server 管理 API 上传和发布。运行工具无需安装 .NET SDK，编译项目时需要项目选定的 SDK 和原生工具链。

## 使用

1. 在 Web 管理台创建应用，取得服务地址、应用标识和发布令牌。
2. 在 Publisher 中连接服务，选择项目、已发布目录或完整归档作为输入。
3. 项目输入先在本机构建；核对版本、目标 RID、重启入口及打包内容。
4. 上传到版本草稿，完成目标平台归档后确认发布渠道与“强制更新”。确认显示服务端计算的各平台影响。已生效发布通过“修改强制更新”显式变更标记；普通新发布不会消除其他强制记录。上传失败会复用已生成归档重试；目录内容改变后重新点击“编译 / 识别产物”再上传。

Windows Publisher 不承诺交叉编译任意 Linux/macOS Native AOT 程序。其他环境产生的最终 ZIP/tar.gz 可作为同一流程的归档输入。版本内容、编辑冲突和渠道状态由 Server 判断。

项目和目录输入仅允许 Windows RID；Linux/macOS 选择对应平台制作的最终归档，保留原始权限和链接。创建草稿使用本次填写的说明，上传已有草稿则保留服务端版本和说明，只补充所需平台；已有说明在管理台明确编辑，不随上传或失败重试隐式覆盖。

重新连接会清除远端应用选择和草稿，验证新连接成功后才允许上传和发布。连接失败时保持未连接，本机已经生成的归档仍可复用；目标摘要、确认内容与请求共用同一个连接地址。

发布或修改强制标记时，如果服务响应丢失或正文不完整，Publisher 会读取一次版本详情核对发布结果，不自动重复提交。若仍无法确认，请先核对服务端版本和渠道状态。看到“本机配置未保存”时，已显示的上传或发布结果仍然有效，无需因此重新提交。

项目输入可以填写发布配置名称，或现有 `.pubxml` 的完整路径。工具分别使用 .NET 的 `PublishProfile` 和 `PublishProfileFullPath`，版本查询与实际构建采用同一份配置；指定的配置不存在时停止，避免忽略配置后构建出错误版本。

MSBuild 属性查询和 `dotnet publish` 都以目标项目所在目录为 `WorkingDirectory`，由 `dotnet` 从该目录向上查找 `global.json` 并选择 SDK。日志记录项目目录、实际 `NETCoreSdkVersion`、目标框架和 RID。

长操作期间锁定发布目标和产物选择，结束后恢复输入；构建、识别、上传和发布分别显示当前阶段。构建日志按 `dotnet` 的 UTF-8 输出读取，中文日志不依赖 Windows 默认控制台编码。

## 构建

以下命令从仓库根目录在 Windows 执行：

```powershell
dotnet build publisher/Vernext.Publisher.slnx -c Release -warnaserror
dotnet run --project publisher/probes/Vernext.PublisherProbe -c Release
./eng/Build-Products.ps1 -Product Publisher -RuntimeIdentifier win-x64
./artifacts/products/publisher/win-x64/Vernext.Publisher.exe
```

源码使用 .NET 11 SDK 和本地 Vernext SDK 项目引用。`net11.0-windows` 自包含单 EXE 固定 .NET 和 Windows Desktop 运行包为 `11.0.1`。启动时按 .NET 标准机制完整解包依赖，使 WPF 混合模式程序集从磁盘加载；PDB/XML 仅用于开发和调试。`eng/Verify-PublisherStartup.ps1 -PublisherPath <EXE>` 直接验证发行程序的窗口启动和正常关闭。

`dotnet run --project publisher/probes/Vernext.PublisherProbe` 的跨 SDK 选择检查需要本机同时安装 .NET 10 和 .NET 11 SDK。探针还检查缺失 SDK 的诊断和 `dotnet` 子进程的中文日志，并在模拟 HTTP 下验证窗口的输入锁定、上传失败重试与归档刷新。

## 完整发布演练

Windows x64 构建 Server 后，指定与该 Server 匹配的 SDK 包版本。验证本地候选时加 `-PackageSource '<包目录>'`。

```powershell
./eng/Verify-Publishing.ps1 -PackageVersion '<SDK 版本>'
./eng/Verify-Publishing.ps1 -PackageVersion '<SDK 版本>' -OldTfm net8.0 -NewTfm net11.0 -MultiFile
./eng/Verify-Publishing.ps1 -PackageVersion '<SDK 版本>' -OldTfm net8.0 -NewTfm net11.0 -Aot
```

脚本启动使用新数据目录的 Native AOT Server，通过管理 API 创建测试应用和临时发布令牌。探针调用 Publisher 的实际构建、ZIP 打包和生成管理客户端，把 Avalonia 示例发布到 stable。示例使用指定的 Vernext NuGet 包，从服务验签、下载、安装并重启到 `2.0.0`，最后再次检查无更新。

旧版安装、SQLite、报告与截图在 `artifacts/publishing-verification/<本次标识>/`；Publisher 本次构建和归档仍由其标准工作目录拥有，绝对路径写入报告。脚本不加载窗口偏好、不读写个人凭据，临时令牌文件在使用后删除，成功时撤销服务中的令牌。需要验证其他 Server 产物时传 `-ServerPath <exe>`。

演练覆盖 `.pubxml` 完整路径导入、缺失配置拒绝、归档摘要与长度、服务发布状态、准备取消、关闭否决、保存失败、配置和日志保留、包外文件保留、真实安装和重启。脚本不操作 Publisher 的发布确认对话框，报告保留 `PublisherConfirmationUiVerified=false`；打包 EXE 的实际窗口验收单独记录在[验证记录](../docs/验证记录.md)。

管理 API 生成客户端位于 `src/Generated/`，不手工修改。Server 契约调整后，在仓库根目录运行 `./eng/Generate-ManagementClients.ps1` 同步 Web 和 Publisher；用 `-Check` 检查一致性。

职责与交互见[更新服务与发布工具设计](../docs/更新服务与发布工具设计.md)，实测边界见[验证记录](../docs/验证记录.md)。
