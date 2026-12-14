# NuGet 发布

SDK 包名为 `Vernext`，采用 MIT 许可；Server 和 Publisher 不放入这个包。当前源码默认交付 Rust helper，C# Native AOT 为源码备选。`1.0.0` 的 Rust 交付属于已记录的历史发布，此前 C# 四 RID 候选也有独立验收记录；当前产物重新验证，不沿用旧结果。GitHub Actions 通过 NuGet Trusted Publishing 获取短期凭据，不保存长期 NuGet API Key。

`Vernext 8.1.1` 已通过 NuGet Trusted Publishing 正式发布到 NuGet.org，官方源签名、包内条目比对和三框架空缓存消费复验均已通过。[NuGet.org 8.1.1](https://www.nuget.org/packages/Vernext/8.1.1) · [正式发布验收记录](./验证记录.md#2026-12-14-vernext-811-nugetorg-正式发布)

自建私有 NuGet 源也已发布 `Vernext 8.1.1`。[自建私有 NuGet 源验收记录](./验证记录.md#2026-12-14-vernext-811-自建私有-nuget-源)

当前暂不处理 Apple Developer ID 证书和公证；它们不是 NuGet 打包或上传的前置条件。NuGet Trusted Publishing 只解决包发布授权，不证明 macOS 平台信任。正式包仍须使用稳定的 helper 发布私钥生成 `.sig` 并通过四 RID 同包验收，不能沿用测试密钥。包内 README 须说明未完成平台签名、公证及 Gatekeeper 验收，不能把 NuGet 发布成功等同于 macOS 应用可免手动放行地运行；helper 签名顺序见[helper 构建与交付](./helper构建与交付.md)。

## 一次性配置

在 NuGet.org 的 Trusted Publishing 中为 Vernext 新增一条配置，不修改其他包的现有配置：

| 字段 | 值 |
| --- | --- |
| 名称 | `Vernext-GitHub` |
| Package owner | `zeek` |
| Scopes | `Push new packages and package versions` |
| Glob Pattern | `Vernext` |
| Publisher | `GitHubActions` |
| Repository Owner | `zeekmeta` |
| Repository | `Vernext` |
| Workflow File | `release.yml` |
| Environment | `release` |

Workflow 只填文件名。它对应仓库的 `.github/workflows/release.yml`，发布作业使用同名 `release` environment。NuGet 登录账号在工作流中设为 `zeek`，不需要另配 Secret。正式 helper 签名使用 `VERNEXT_HELPER_SIGNING_KEY`，与 NuGet 凭据分开。

注册受信任的发布策略时，可查阅 [NuGet Trusted Publishing 官方说明](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)。

## 日常发布

1. 在 `sdk/src/Vernext.csproj` 的 `Version` 中写入完整版本（含适用的预览后缀），同步 `PackageReleaseNotes`。发布工作流使用 MSBuild 评估的 `PackageVersion`。发布前核对包内 README、接入指南和平台证据。
2. 打开 GitHub Actions `Build and verify SDK`。默认两个选项均关闭，只用临时密钥生成 `0.1.0-ci.<run>.<attempt>` 候选并验收。在 `main` 上选择 `signed_package_only` 生成正式签名包并验收，选择 `publish` 则在验收成功后推送 NuGet.org。两者同时勾选时仅组包验收。普通 push、PR、tag 不触发。
3. `release.yml` 使用 .NET 11 SDK，按需补装旧框架运行所需的 .NET 8 或 10 工具链。原生矩阵按源码固定调用构建 helper，验证安装、恢复及源码专项。`package` 汇总四 RID、统一签名并组包一次。
4. 四 RID（Windows x64、Linux x64、macOS arm64/x64）分别与 `net8.0`、`net10.0`、`net11.0` 组成 12 个并行消费作业。各作业验证同一包的版本和摘要，产生 24 条 JIT 单文件与 Native AOT 主结果。独立作业再验证 macOS 双架构 ad-hoc 签名 AOT bundle 的 `net8.0 → net11.0` 升级，以及 Windows/Linux x64 多文件自包含应用从三种 TFM 到 `net11.0` 的无界面升级。
5. `verify-reports` 作业在候选与正式发布两种运行中都执行 `eng/Assert-ReleaseReports.ps1`，核对同包的 24 条主结果、辅助消费场景、2 份 macOS 签名 bundle 报告和 6 份无界面升级报告。正式 `publish` 作业依赖该门禁通过，在取得 NuGet 短期凭据前再次核对包摘要，再推送已验证文件。包和各平台报告保存在本次 Actions 资产中。
6. NuGet.org 校验和索引完成后，从官方源还原安装，核对包内资产并运行消费验证。NuGet.org 会添加仓库签名，因此整个 nupkg 的摘要可能变化，比较应覆盖包内 DLL、targets、helper、签名及版权文件。

同一个包名和版本不能覆盖。工作流不会将同版本重复发布当作成功；成功发布后需要修改内容时使用新版本。仅凭据步骤失败时，可在修复受信配置后重跑失败作业，继续使用已经验证的包。

仅发布到自定义 NuGet 源时，在 `main` 上指定 `signed_package_only=true`、`publish=false`。等 `verify-reports` 通过后，从同一次运行下载 `vernext-package`，核对版本、SHA-256、发布公钥和四份 helper 签名。使用目标源的发布凭据推送同一个包，例如将目标源设为 `https://nuget.example.com/v3/index.json`。发布后从该源下载并用空缓存还原，核对原包摘要和实际消费版本。

桌面示例使用根 `Directory.Build.props` 的 `VernextConsumerVersion`，当前默认从 NuGet.org 消费 `8.1.1`。后续版本通过官方源复验后再更新该默认值。目标框架由 `VernextSampleTargetFramework` 单独选择，默认 `net8.0`。从自定义源验收 .NET 11 示例时，还原和构建都传入 `-p:VernextConsumerVersion=<待测包版本> -p:VernextSampleTargetFramework=net11.0`，并从输出的 `Vernext.Avalonia.runtimeconfig.json` 核对 `runtimeOptions.tfm`。

Server 消费探针默认编译当前 SDK 源码。`Verify-Server.ps1` 可指定 `-PackageVersion` 验证 NuGet 消费，`Verify-Publishing.ps1` 用该参数选择与待测 Server 匹配的 SDK 包。本地候选包通过 `-PackageSource` 指定还原目录。

SDK 包探针与当前源码共用清单、渠道和安装契约检查，由 `Verify-Packages.ps1` 传入本次实际受测包的版本，不默认指向旧发行包。源码新增 API 时先验证匹配的候选包；历史包的复验应使用对应版本的探针。

## 本地打包与验证

Vernext 是采用 MIT 许可的开源项目。根目录 `LICENSE.txt` 是项目许可证，打包时以 `licenses/Vernext.LICENSE.txt` 随 SDK 交付。NuGet 元数据使用 `MIT` SPDX 表达式，第三方依赖保留各自许可证。

使用 .NET 11 SDK 和 PowerShell 7，在仓库根目录运行：

```powershell
./eng/Verify-Helper.ps1
./eng/Verify-Packages.ps1 -PackagePath '<最终候选 nupkg>' -TargetFramework net11.0 -CheckOptimizedPublish
```

验证输出目录必须是新目录。本地按 `eng/Build-DirectoryHelper.ps1` 的固定方法调用生成本机 helper 与隔离签名包，已有包验证不需要私钥或重建 helper。当前主机验证 JIT/AOT 消费、真实更新、恢复、离线许可与 AOT 裁剪结果；不能将本机结果表述为最终包已在所有平台运行。

NuGet 的 `licenses/` 只携带选定实现的许可：默认 Rust 使用 `sdk/helper-rust/licenses/` 的工具链与依赖声明；C# 使用固定 Native AOT 运行时包的 RID 对应声明。完整正文编入 SDK。消费应用可调用 `VernextLicenses.GetText()` 离线读取，发布目录无需复制许可文件。源码固定选择、自行签名和构建细节见[helper 构建与交付](./helper构建与交付.md)。

NuGet 页面展示从 `sdk/README.md` 打包的 `README.md`，内容包括安装、最短接入及平台限制。[SDK 接入指南](./SDK接入指南.md) 同包提供为 `docs/SDK-Guide.md`，消费者从 NuGet 下载后即可阅读。维护、签名组包和验收命令留在仓库文档。已发布版本的包内 README 随包固定，页面更新随新的包版本发布。
