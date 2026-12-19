# 明惑

明惑是一款面向 Windows 的学习辅助工具，计划在学生使用 Edge、Adobe Acrobat Reader 或 Microsoft Word 阅读本地 PDF、DOCX 时，提供当前阅读位置的简短要点、详细讲解、追问和原文出处预览。

在“追问”中可按文档查看本机问答，每页显示 12 条。点击“更早问答”或“较新问答”翻页，输入中的草稿会保留。翻页只读取本机记录，发送新问题时仍只使用最近最多 3 轮对话作为历史上下文。

点击历史问答中的页码或段落可预览提问时的原文。浏览其他位置后，点击“返回出处”可回到打开预览时的页或段落。文档版本不匹配或位置已缺失时，记录仍可阅读，位置标为“原文不可用”。

在原文预览中点击“上一处”或“下一处”，可按文档索引顺序直接查看相邻的页或段落。也可以从下拉列表选择位置，再点击“查看位置”。加载失败时，点击“重试预览”可重新请求同一版本的同一位置。点击“关闭预览”或按 Esc 返回。

## 当前进度

已提供 M0 的文档解析、预览和模型协议验证工具。可使用 PostgreSQL 完成安装实例注册、健康检查，以及 M2 的文档预留、流式上传、后台解析和索引下载。Windows 桌面资料窗口支持同意后导入、查看分析状态，以及重启后恢复待上传记录。

如果文件发出后应用意外退出，重新打开明惑时，资料窗口会自动核对上次遗留的“等待上传”记录。云端已接收的资料会显示最新分析状态。若云端仍在等待文件，请点击“继续上传”。自动核对只查状态，不会重发文件。

点击“继续上传”后，明惑会先核对云端状态。核对期间可点击“取消上传”，稍后再继续。若云端已进入分析队列，明惑会同步状态，无需重新发送原文件。

如果原文件已移动或更改，按提示选择原始版本。即使文件改名，只要格式和内容一致，也能沿用原记录。选错时可直接重选，取消会保留原记录。要上传修改后的版本，请重新导入。

手动刷新时，窗口会显示正在查询的资料数量和完成提示。点击“停止查询”可取消本轮尚未完成的状态请求。已刷新的结果和当前选中的资料会保留，可再次点击“刷新状态”。后台分析和后续自动刷新会继续。

刷新多份资料时，桌面端最多同时查询 3 份资料的分析状态。自动刷新期间，手动刷新按钮暂时不可用。单份请求超时或响应异常时，窗口保留该资料上次的状态，继续刷新其他资料，并提示未能刷新的数量。尚未在服务端预留的待上传资料仍可继续上传。

## 项目文档

- [软件需求文档 v1.0](docs/product/明惑-软件需求文档-v1.0.md)
- [软件开发与审核规范 v1.0](docs/product/明惑-软件开发与审核规范-v1.0.md)
- [GitHub 开发协作规范](AGENTS.md)

## 开发与验证

| 组件 | 计划使用的开发环境 |
| --- | --- |
| Windows 桌面端 | Windows x64、PowerShell 7、.NET 10 SDK、C# WPF。实机基线为 Windows 10 22H2 与 Windows 11 24H2 |
| 后端 | Linux x64、Python 3.12、FastAPI、PostgreSQL 16、Docker Compose |
| OCR 与模型 | Tesseract 5（简体中文与英文）、自托管 Ollama |

从仓库根目录安装已锁定的解析器依赖并运行检查。

~~~powershell
python -m pip install --require-hashes -r backend/requirements-dev.lock
python -m ruff check backend
python -m pytest backend/tests -q
~~~

解析命令、样本说明和验证范围见 [M0 文档解析验证](docs/review/m0-document-parser.md)。后端注册、迁移与数据库测试见 [M1 安装实例注册验证](docs/review/m1-installation-registry.md)。文档接口和验证范围见 [M2 文档预留验证](docs/review/m2-document-reservations.md)。上传、Worker 与首版验收进度见 [M2 原文件上传与索引验收](docs/review/m2-source-analysis.md)。完整软件的构建、集成测试和发布验收见开发与审核规范第 11 节。

Windows 上可以用 [桌面联调脚本](scripts/test-windows.ps1) 启动本机 HTTPS 服务、独立 PostgreSQL 16 测试库和后台 Worker，验证重启恢复、原文预览与删除。环境准备和运行命令见 [Windows 上传恢复联调](docs/review/m2-source-analysis.md#windows-上传恢复联调)。

## 启动 Windows 资料窗口

在 Windows 上安装 .NET 10 SDK，并准备可访问的明惑 HTTPS 服务。将下面的示例地址替换为实际服务地址。

~~~powershell
$env:MINGHUO_SERVICE_URL = 'https://minghuo.example'
dotnet restore Minghuo.sln --locked-mode
dotnet run --project desktop/Minghuo.App -c Release
~~~

可运行 WPF 窗口、SQLite 与 DPAPI 验证程序，命令见 [桌面资料窗口验证](docs/review/m2-desktop-library.md)。已分析资料可启动本机阅读定位，Tesseract 配置及选窗步骤见 [阅读定位验证](docs/review/m3-reading-locator.md)。

## 协作

从最新 `origin/main` 创建短期任务分支，通过 PR 提交审核。PR 写明范围、验证证据、风险或未验证项及回滚方式。由仓库所有者审核并合并。
