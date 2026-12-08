# M0 文档解析验证

本记录覆盖 M0 的 PDF/DOCX 解析原型。正式发布的验收条件见 [开发与审核规范](../product/明惑-软件开发与审核规范-v1.0.md)。

## 复现

使用 Python 3.12 x64，从仓库根目录安装已锁定依赖并运行检查。

~~~powershell
python -m pip install --require-hashes -r backend/requirements-dev.lock
python -m ruff check backend
python -m pytest backend/tests -q --junitxml=artifacts/backend-tests.xml
~~~

从仓库根目录进入 `backend`，将示例路径替换为合成文档路径。默认在标准输出返回 UTF-8 JSON。指定物理页时在标准输出写 PNG。错误输出使用稳定原因码，进程退出码为非零。

~~~powershell
Set-Location backend
python -m minghuo.parser docx path/to/sample.docx
python -m minghuo.parser pdf path/to/sample.pdf
python -m minghuo.parser pdf path/to/sample.pdf --file-page 1
python -m minghuo.parser pdf path/to/sample.pdf --tesseract path/to/tesseract.exe
~~~

扫描件需提供 Tesseract 5 及可用的 `chi_sim`、`eng` 语言包。解析会在文本较少的物理页尝试 OCR。请使用合成或获许可样本运行原型。

## 验证范围

- 文本 PDF 使用 pypdf 检查加密状态、页数和页标签，PDFium 提取文字并渲染预览。物理页从 1 起算。
- DOCX 读取主文档与段落样式，保留正文顺序、表格段落、标题路径和可解析的数学文本。异常 ZIP、宏和 XML DTD 会被拒绝。
- 自动测试在运行时生成样本。OCR 注入测试验证回退路径、页序和尺寸上限，识别准确率需通过真实中英文样本另行测量。
- 此入口供本地验证。服务端进程隔离、系统级资源配额、文档 revision 发布和 API 集成由后续阶段实现。M0 的双 Windows 采集和实际模型验证仍需完成。

## 模型结构化输出探针

启动有权访问的 Ollama 后，从 `backend` 执行：

~~~powershell
python -m minghuo.model_probe --base-url http://127.0.0.1:11434 --model qwen3:14b
~~~

探针仅发送合成片段。校验返回内容的字段、要点长度、证据 ID 和结束状态，成功输出 `MODEL_SCHEMA_OK`。自动测试通过本机模拟 HTTP 服务验证协议与错误路径。发布验收使用实际部署模型和规范要求的质量样本。
