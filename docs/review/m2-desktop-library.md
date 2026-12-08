# 桌面资料窗口验证

资料窗口通过 Windows 文件选择器接收本地 PDF 和 DOCX。客户端先检查格式和内容摘要。上传确认显示文件名和目标服务地址，用户同意后才新增本机导入记录和发起网络请求。

本机资料库使用 Microsoft.Data.Sqlite，开启 WAL、外键和 secure_delete。文档 ID 与同意版本在发送请求前持久化，文件名与路径经 DPAPI 当前用户保护。重新打开程序后，可从资料列表恢复待上传记录。文件位置变更时，可重新选择摘要一致的文件并复用原文档 ID。不同服务地址使用不同的本机资料库。

## 复现

在 Windows 上使用 .NET 10 SDK，从仓库根目录运行。

~~~powershell
dotnet restore Minghuo.sln --locked-mode
dotnet build Minghuo.sln -c Release --no-restore
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- artifacts/desktop-check
~~~

冒烟程序加载真实 WPF 窗口和已保存的 SQLite 资料，并检查继续上传按钮。测试也覆盖资料库重开、文件移动后保留名称、DPAPI 加密、较旧状态拒绝覆盖以及桌面导入客户端。手工文件选择和确认操作、双 Windows 阅读器矩阵、窗口采集和学习浮层仍待实机验收。
