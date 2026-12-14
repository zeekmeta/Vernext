# Server / Publisher 0.3.0

本版为预发布版，使用签名更新的应用配套 Vernext SDK `7.0.0`。

## 更新内容

- Server 在签名清单中提供归档的 `url`、`size` 和 `sha256`。相对下载地址由实际路由生成，客户端以清单地址为基准解析，保留反向代理的路径前缀。
- Server 按应用、渠道和 RID 分页提供已生效版本的历史。下载端点支持 HTTP `Range`，SDK 可使用断点续传及本地缓存。
- Windows Publisher 继续通过管理 API 构建、打包、上传和发布。由 Server 生成并签署客户端清单。

## 下载与运行

预发布提供 Windows x64、Linux x64、macOS arm64 和 macOS x64 的 Server 归档，以及 Windows x64 的 Publisher 归档。`SHA256SUMS` 列出五个归档的摘要，每个归档内含 `build.json`，Server 归档同时包含 HTTP 验证报告。[预发布下载](https://github.com/zeekmeta/Vernext/releases/tag/apps-v0.3.0)

解压后用 `./Vernext.Server --urls http://127.0.0.1:8765 --data ./data` 启动服务。Windows 使用 `./Vernext.Server.exe`。首次启动按终端输出的地址初始化管理员。Web 管理台随 Server 交付，Linux 运行需要系统 `libsqlite3.so.0`。macOS 产物尚未完成 Developer ID 签名、公证和 Gatekeeper 验收。

在 Windows 上运行 `Vernext.Publisher.exe`，用管理台提供的服务地址和应用发布令牌连接。Server 和 Publisher 均自带运行时，Publisher 编译应用时仍需要该应用使用的 SDK 和原生工具链。

## 配套升级

SDK `6.0.0` 要求旧签名清单中的 `releaseId`、`artifact.id`、`artifact.path` 和 `artifact.format`。新 Server 在同一地址返回新格式。已有 `6.0.0` 客户端的部署应安排服务切换窗口，并通过新版应用安装包完成客户端升级。自建签名来源也需要生成新格式。

Server 数据目录使用 schema 4。部署切换前停止服务并备份完整数据目录，其中包含数据库、归档和签名私钥。其他旧 schema 版本必须使用匹配的 Server 读取。

## 构建与验收

`Build and release applications` 在四个对应平台构建 Server 并运行 HTTP 验证，在 Windows 构建 Publisher 并运行窗口回归。流水线归档并上传当次已验证的产物。Windows 的实际桌面升级证据见仓库验证记录。
