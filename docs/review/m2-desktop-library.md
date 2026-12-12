# 桌面资料窗口验证

资料窗口通过 Windows 文件选择器接收本地 PDF 和 DOCX。客户端先检查格式和内容摘要。上传确认显示文件名和目标服务地址，用户同意后才新增本机导入记录和发起网络请求。

本机资料库使用 Microsoft.Data.Sqlite，开启 WAL、外键和 secure_delete。文档 ID 与同意版本在发送请求前持久化，文件名与路径经 DPAPI 当前用户保护。重新打开程序后，可从资料列表恢复待上传记录。文件位置变更时，可重新选择摘要一致的文件并复用原文档 ID。不同服务地址使用不同的本机资料库。

## 上传进度和取消

确认上传后，资料窗口先核对文件，再按实际写入请求流的字节数显示进度。全部字节发出后，窗口提示等待服务确认。服务确认后，资料列表显示排队、解析或就绪状态。

点击「取消上传」会停止本次请求并保留本机导入记录。选择「继续上传」时，客户端先查询服务状态。已排队的资料会直接刷新状态，仍需上传的资料将从文件开头重新发送。冒烟测试覆盖分块计数、途中取消、重新发送和已排队时避免重复上传。

若前一次上传仍在回滚，服务可能返回可重试的 `409 REQUEST_IN_PROGRESS`。客户端分别等待 250、500 和 1000 毫秒，每次先查询状态，仅在仍等待上传时重发。三次重试共用原上传的五分钟时限。其他冲突交由调用方处理。

在已迁移的本机 HTTPS 测试服务和 Worker 上，准备至少 2 MiB 的合成 PDF 或 DOCX，使用以下命令验证取消和恢复。证书文件应为该回环服务使用的公钥证书。

~~~powershell
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- --live-interrupt artifacts/desktop-check https://localhost:36545 artifacts/test-cert.pem artifacts/sample.docx
~~~

测试在客户端写入 1 MiB 后取消请求，重开资料库并核对本机及云端的等待上传状态，随后沿用原文档 ID 上传，验证索引、预览、删除回执及源文件摘要。

## 复现

在 Windows 上使用 .NET 10 SDK，从仓库根目录运行。

~~~powershell
dotnet restore Minghuo.sln --locked-mode
dotnet build Minghuo.sln -c Release --no-restore
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- artifacts/desktop-check
~~~

冒烟程序加载真实 WPF 窗口和已保存的 SQLite 资料，并检查继续上传按钮。测试也覆盖资料库重开、文件移动后保留名称、DPAPI 加密、较旧状态拒绝覆盖以及桌面导入客户端。手工文件选择和确认操作、双 Windows 阅读器矩阵、窗口采集和学习浮层仍待实机验收。

## 移除资料

选择一份资料并点击「移除资料」。确认后，阅读浮层关停正在进行的采集和讲解，释放本次阅读涉及的索引。客户端使用 SQLite 事务删除该资料的本机记录、问答和重试数据，仅保留云端删除所需的文档与操作标识，并请求截断 WAL。电脑上的原文件会保留。

云端尚未确认时，资料窗口显示待处理数量和「重试删除」。恢复联网或重启后会继续同步。七天回执过期后，客户端会向服务验证该资料已不存在，再清除本机的待处理标识。

冒烟测试覆盖本机 schema 升级、离线续删、拒绝将通用 `404` 视为删除凭据、回执过期和原文件摘要不变。Windows 10 与 Windows 11 实机上的共享中移除仍需人工验证。
