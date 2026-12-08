# 明惑

明惑是一款面向 Windows 的学习辅助工具，计划在学生使用 Edge、Adobe Acrobat Reader 或 Microsoft Word 阅读本地 PDF、DOCX 时，提供当前阅读位置的简短要点、详细讲解、追问和原文出处预览。

## 当前进度

已提供 M0 的文档解析、预览和模型协议验证工具。可使用 PostgreSQL 完成安装实例注册、健康检查，以及 M2 的文档预留、流式上传、后台解析和索引下载。Windows 桌面核心支持本地校验、上传及验证下载后的索引。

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

## 协作

从最新 `origin/main` 创建短期任务分支，通过 PR 提交审核。PR 写明范围、验证证据、风险或未验证项及回滚方式。由仓库所有者审核并合并。
