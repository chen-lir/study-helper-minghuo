# 明惑

明惑是一款面向 Windows 的学习辅助工具，计划在学生使用 Edge、Adobe Acrobat Reader 或 Microsoft Word 阅读本地 PDF、DOCX 时，提供当前阅读位置的简短要点、详细讲解、追问和原文出处预览。

## 当前进度

当前阶段建立仓库与协作结构。客户端、后端和 CI 将随里程碑加入。下一阶段是 M0 技术验证，验证 Windows 单窗口采集、OCR、PDF/DOCX 解析和模型结构化输出。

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

当前仓库只有文档和协作配置，尚无可运行的应用构建或测试入口。应用入口落地后，在仓库根目录按开发与审核规范第 11 节还原锁定依赖。桌面端使用 `dotnet build Minghuo.sln` 和 `dotnet test Minghuo.sln`，后端使用 `python -m ruff check backend` 和 `python -m pytest backend/tests`。完整参数、集成测试和发布验收见该规范。

## 协作

从最新 `origin/main` 创建短期任务分支，通过 PR 提交审核。PR 写明范围、验证证据、风险或未验证项及回滚方式。由仓库所有者审核并合并。
