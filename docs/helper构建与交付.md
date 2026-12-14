# helper 构建与交付

默认 helper 是 `sdk/helper-rust` 中的 Rust 程序，按四 RID 随一个 Vernext NuGet 分发。`sdk/helper-csharp` 完整保留 C# Native AOT 备选。应用无需 GitHub、helper 编译工具链、密钥或语言选择代码；一个包只包含一种实现。

## 源码中固定选择

`eng/Build-DirectoryHelper.ps1` 末尾默认调用 `Build-RustHelper`。自行打包者需要 C# 时，只将这一行改为 `Build-CSharpHelper`，之后仍使用下文相同的验证、签名和组包命令；没有 `-Helper` 参数、环境变量开关、运行时工厂或自动回退。两种具体方法分别负责自身构建、原生安装测试与许可输出，其余流程共用。

构建输出统一为 `publish/Vernext.Directory.Helper[.exe]` 和 `publish/licenses/`。新建输出与签名资产目录，避免混用此前构建产物；源码维护者用自己的 ECDSA P-256 密钥签名并重新组包，对应公钥自动嵌入 SDK。只替换已发布包里的 helper 会被验签拒绝。切换实现不替换未完成事务保留的匹配 helper。

## 一个手动流程

GitHub Actions `Build and verify SDK`（`release.yml`）只有 `workflow_dispatch`；普通 push、PR、tag 不触发。默认 `publish=false`、`signed_package_only=false`，只生成测试签名候选和报告。

1. Windows x64、Linux x64、macOS arm64/x64 在各自原生主机构建选定 helper，运行对应原生安装测试，以及共用的测试签名专项检查。
2. 汇总本次同一源码的四个程序与适用许可，统一签名，只组装一个 NuGet 包。
3. `verify` 按四 RID × `net8.0`、`net10.0`、`net11.0` 并行运行 12 个消费作业。每个作业核对同一包的 SHA-256、版本和包内四 RID，运行 JIT 单文件和 Native AOT，汇总 24 条主结果。`net11.0` 另做优化 AOT 发布检查。
4. `verify-macos-bundle` 在两个 macOS 架构上分别将 ad-hoc 签名的 Avalonia Native AOT 应用从 `net8.0` 升到 `net11.0`，用 `codesign --verify --strict` 复核整个 `.app`。`verify-cross-runtime` 在 Windows x64、Linux x64 上各运行 `net8.0`、`net10.0`、`net11.0` 到 `net11.0` 的多文件自包含无界面升级。两类作业均复用同一个包。
5. 候选验收和正式发布都由 `verify-reports` 运行 `eng/Assert-ReleaseReports.ps1`，核对 24 条消费主结果、各辅助场景、2 份 bundle 和 6 份无界面升级报告及其包版本和摘要。
6. 在 `main` 上选择 `signed_package_only=true` 时，流程使用正式发布密钥和项目版本，验收结束后只保留产物，不推送。仅当 `publish=true` 且 `signed_package_only=false` 时，`publish` 才会在 `verify-reports` 通过后复核包摘要并用 Trusted Publishing 推送同一个文件至 NuGet.org。

| RID | 原生 runner |
| --- | --- |
| win-x64 | windows-2022 |
| linux-x64 | ubuntu-22.04 |
| osx-arm64 | macos-15 |
| osx-x64 | macos-15-intel |

工作流在 runner 的独立目录安装 `11.0.x` SDK，按作业需要补装 `8.0.x` 或 `10.0.x` 以运行旧框架探针。默认 Rust 方法在源码目录调用 cargo，runner 的 rustup 按 `rust-toolchain.toml` 选择 `1.96.0`，使用 `--locked`。C# 方法发布 `net11.0`，固定 Native AOT 运行时 `11.0.1`。本轮平台实测进度见[验证记录](./验证记录.md)。

仓库根目录使用已安装的 .NET 11 SDK，不设置 `global.json`。C# helper 的发布运行时由 `Directory.Build.props` 统一固定，`CopyHelperNotices` 从 MSBuild 实际解析的 Native AOT 运行时包目录提取许可并核对版本。验证报告记录实际 SDK 版本。

两种实现通过 `eng/Verify-ArchiveLimits.ps1` 消费 `sdk/fixtures/archives/` 中相同字节，检查扩展头预算、PAX size 及无效记录、GNU 长路径、ZIP64 扩展区限制、ZIP CRC32 和 TAR 头校验和。样本由 `eng/Generate-ArchiveFixtures.py` 生成并纳入源码；大型 ZIP64 零填充样本以 `.zip.gz` 压缩保存，验收脚本还原 ZIP 字节再执行 `prepare`，报告记录最终归档摘要和结果。运行归档验收不需要 Python，也不在构建时重新生成样本。

`eng/Verify-Helper.ps1` 还会对同一份原生程序运行 `eng/Verify-HelperTransactions.ps1`。共享脚本通过 CLI 检查完整 journal 的 65535、65536、65537 字节边界、回滚后结果写入中断、原有诊断、持锁重放及两份计划交错提交。Windows 上另测重启结果持续被读取时的超时诊断、原记录保留和重放不重复启动。短暂占用后恢复、源文件缺失时立即失败由各实现的原生测试覆盖。macOS 上另测无重启入口的完整 bundle 替换。检查结果、平台跳过项和程序摘要写入 `helper-transactions/report.json`，随对应 RID 的 `helper-report-<rid>` 上传。

常规工作流从同一提交构建 SDK、协议和 helper。中转原生资产保留 7 天，最终包和验收报告保留 90 天。复验已有包时直接使用已组装的 nupkg，并核对 SHA-256。自建私有 NuGet 源发布的 `8.0.1` 复用了已有的正式签名资产，具体来源见 [8.0.1 验收记录](./验证记录.md#2026-12-12-vernext-801)。

## 签名与许可

正式发布使用 GitHub Secret `VERNEXT_HELPER_SIGNING_KEY` 中稳定的 ECDSA P-256 私钥，不每轮换钥。候选验证自动生成临时密钥，不读取正式密钥。SDK 打包时内嵌公钥；私钥不进入源码、NuGet 或消费应用，临时文件在签名后删除。

`.sig` 只授权 SDK 执行 helper，与应用清单签名分别管理，不替代 Windows Authenticode 或 Apple Developer ID / 公证。若平台签名改变二进制，先平台签名，再生成 Vernext `.sig`。保留事务使用其匹配 helper，不能任意替换恢复程序。

当前暂不配置 Apple Developer ID 证书或提交公证，保留现有本地签名用于开发验证；这不影响继续构建和验收，也不改变 helper `.sig`、内嵌公钥或事务恢复规则。无需新增证书配置或跳过验签的选项。本地 ad-hoc 签名通过不等于 Gatekeeper 放行，不能据此宣称已完成 macOS 正式分发验收。

从源码构建 macOS helper 时保留已有平台签名。对链接器输出的未签名程序先执行 ad-hoc 签名，再用 `codesign --verify --strict` 检查最终文件。正式组包使用这些字节生成 Vernext 发布者签名。

`Publish-DirectoryHelper.ps1` 接受已经构建的 `-HelperPath` 或调用固定构建方法，输出 RID 程序、`.sig` 和公钥。程序相邻的 `licenses/` 必须随产物交付；签名阶段不猜测语言，也不从另一次构建补入许可。Rust 携带覆盖四目标的工具链 HTML 声明与依赖文本声明，C# 从固定 Native AOT 运行时包提取 RID 对应的 LICENSE/Notices。NuGet 的 `licenses/` 保留原件。签名暂存时由 Python 3 标准库汇总完整许可正文，作为资源编入 SDK。应用可通过 `VernextLicenses.GetText()` 离线读取。Windows 的 helper 和签名内嵌；Unix 原生文件由 `buildTransitive` targets 选取并部署，macOS 签名放入 `Contents/Resources/`。

## 本地验证

仓库根目录使用 PowerShell 7 和 .NET 11 SDK。只修改托管 SDK 或清单来源时，可以先构建 SDK 并运行不依赖 helper 的检查探针。

```powershell
dotnet build sdk/Vernext.slnx -c Release -warnaserror
dotnet run --project sdk/probes/Vernext.DirectoryExecutorProbe -c Release -- --check-only
```

涉及 helper 或包分发时，按改动范围运行以下入口。发布的 SDK 包位于 `artifacts/products/sdk/`。

```powershell
# 构建当前选定的实现，macOS 会检查平台签名。Vernext 发布签名在组包前生成。
./eng/Build-DirectoryHelper.ps1 -OutputDirectory artifacts/helper-local

# 一条命令完成本机安装、恢复、签名组包和 JIT/AOT 消费。
./eng/Verify-Helper.ps1

# 工作流构建阶段：安装检查 + 需要测试私钥的专项，完整消费留给最终包。
./eng/Verify-Helper.ps1 -SourceFixtures

# 验证已有包，不重新签名或构建 helper。
./eng/Verify-Packages.ps1 -PackagePath '<候选 nupkg>' -TargetFramework net11.0 -CheckOptimizedPublish

# 在 Windows x64 或 Linux x64 验证多文件自包含升级。
./eng/Verify-HeadlessUpgrade.ps1 -PackagePath '<候选 nupkg>' -OldTfm net8.0 -NewTfm net11.0

# 自行签名已有原生产物；保留其相邻 licenses/。
./eng/Publish-DirectoryHelper.ps1 -SigningKeyPath '<自己的 P-256 PEM 私钥>' `
    -HelperPath '<publish/Vernext.Directory.Helper>' -AssetsDirectory '<新的签名资产目录>'

# 已暂存签名资产时手动组包，必须明确指定目录。
./eng/Build-Products.ps1 -Product Sdk -HelperAssetsDirectory '<签名资产目录>'
```

验证输出使用新目录，避免混入旧产物。本机单 RID 候选只证明当前系统；正式交付要求同一四 RID 最终包完成矩阵验证。NuGet 凭据配置与发布步骤见[NuGet 发布](./NuGet发布.md)。

本机默认验证需要 PowerShell 7、Python 3、rustup、.NET 11 SDK 及本平台 Native AOT 工具链。按所选 TFM 安装相应运行时以运行框架依赖探针。Rust 原生安装测试使用 cargo，共用的包消费无响应测试进程复用 C# 探针，探针不随 NuGet 分发。
