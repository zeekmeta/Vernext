# Vernext

Vernext 为 .NET 桌面应用提供全量归档更新，采用 MIT 许可。应用用 SDK 检查、下载并准备更新，在业务保存和关闭确认完成后交给原生更新器安装。SDK 可以独立接入，Server 和 Publisher 按需使用。

| 产品 | 用途 | 开始使用 |
| --- | --- | --- |
| SDK | 面向 .NET 8+，默认随包交付 Rust 更新器 | [NuGet.org 7.0.0](https://www.nuget.org/packages/Vernext/7.0.0) · [快速接入](sdk/README.md) · [更新流程与接入指南](docs/SDK接入指南.md#更新流程) |
| Server | .NET 11 Native AOT 服务，保存、管理和签名发布更新，提供内嵌 Web 管理台 | [运行与部署](server/README.md) |
| Publisher | .NET 11 WPF 单文件工具，在 Windows 本地构建、打包、上传和发布应用 | [使用与构建](publisher/README.md) |

[下载 Server / Publisher 0.3.1 预发布版](https://github.com/zeekmeta/Vernext/releases/tag/apps-v0.3.1) · [运行要求与升级说明](docs/releases/apps-0.3.1.md) · [0.3.0 发行说明](docs/releases/apps-0.3.0.md) · [Avalonia 桌面更新示例](samples/Vernext.Avalonia/README.md)

## 开发与发布

源码开发和 CI 使用 .NET 11 SDK 与 PowerShell 7。Server 构建另需 Node.js 24 和目标平台的 Native AOT 工具链，默认 helper 使用仓库固定的 Rust 工具链。SDK 类库仍以 `net8.0` 为消费基线。

- `eng/Verify-Packages.ps1 -TargetFramework <TFM>` 验收指定 SDK 包在 `net8.0`、`net10.0` 或 `net11.0` 的消费。
- `eng/Verify-HeadlessUpgrade.ps1` 验收 Windows/Linux x64 上多文件自包含应用的无界面升级。`eng/Assert-ReleaseReports.ps1` 在候选验收和正式发布时核对同一包的消费与升级报告。
- `eng/Verify-Server.ps1` 验收原生 Server 或 Docker 镜像。原生模式可用 `-BaselineServerPath` 演练 schema 4 前滚和备份回退。

- [工程结构与组件职责](docs/项目总纲.md) · [开发规范](开发规范.md)
- [SDK 与 helper 构建、产物和验证](docs/helper构建与交付.md) · [NuGet 发布](docs/NuGet发布.md)
- [Server API 与发布工具设计](docs/更新服务与发布工具设计.md) · [管理台设计](docs/前端管理台设计.md)
- [默认目录执行器](docs/默认目录执行器.md) · [验证记录](docs/验证记录.md)
