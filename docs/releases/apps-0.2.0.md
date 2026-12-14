# Server / Publisher 0.2.0

本版为预发布版，增加渠道发布的强制更新选择。SDK 和 Rust helper 继续使用正式 `Vernext 4.0.0`，无需更新 NuGet。

## 更新内容

- Server 按应用、渠道及实际 RID 的有效发布计算最新版本和最高强制版本，并在同一快照中生成签名清单。普通新版保留其他有效发布的强制要求；取消强制或撤回只移除当前发布的贡献。
- Web 管理台与 Windows Publisher 可在发布时选择强制更新、查看各平台影响，并显式修改已有发布的标记。服务端通过修订校验防止覆盖并发变更，响应未知时客户端重读实际结果。
- 应用继续决定提示、使用限制和退出协调；安装、恢复及重启使用原有 SDK/helper 流程。

## 下载与运行

Server 提供 `win-x64` ZIP，以及 `linux-x64`、`osx-arm64`、`osx-x64` tar.gz；Publisher 提供 Windows x64 ZIP。归档包含程序、许可证、构建来源及发行说明，Server 另含对应原生产物的 HTTP 验证报告。`SHA256SUMS` 列出五个归档的 SHA-256。

解压 Server 后运行：

```powershell
# Windows
./Vernext.Server.exe --urls http://127.0.0.1:8765 --data ./data
```

```sh
# Linux / macOS
./Vernext.Server --urls http://127.0.0.1:8765 --data ./data
```

首次启动后按终端输出的初始化地址设置管理员。管理台已嵌入 Server，无需额外部署静态文件。Linux 运行需要系统 `libsqlite3.so.0`；macOS 产物未做 Developer ID 签名、公证及 Gatekeeper 验收。

Windows Publisher 解压后运行 `Vernext.Publisher.exe`，使用管理台提供的服务地址和应用发布令牌连接。运行两个产品均无需安装 .NET Runtime；Publisher 编译消费项目时需要该项目使用的 SDK 和原生工具链。

## 数据格式与升级

Server 使用 schema 4，保存渠道发布的强制标记，检查时动态签名。旧预发布数据库（包括 schema 3）会在监听和清理前拒绝启动，保留原数据库、归档和私钥，不自动迁移。

验证本版请使用新的隔离数据目录；旧数据继续使用匹配的服务版本。备份或迁移部署位置时停止服务后复制整个数据目录，不能只复制数据库文件；复用 Docker 数据卷也须匹配数据格式。

## 构建与验收

手动 `Build and release applications` 工作流在四个对应 RID 的原生运行器上构建和运行 Server HTTP 检查；Windows 另验证生成管理契约、Web 测试与 Publisher 窗口回归。全部通过后上传同批归档，不重新构建。源码验证中的渠道/RID 用例是服务协议检查，不等于安装消费应用。

本轮已有 Windows Publisher 强制发布、取消确认及修改标记的原生窗口验收；Linux/macOS 不提供 Publisher。Web 测试为组件测试，未包含真实浏览器管理操作。本次不部署生产服务或发布 Docker 镜像。
