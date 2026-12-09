# M3 本机阅读定位验证

桌面定位器接收已验证的文档索引、OCR 正文行及其纵向位置。输入还需携带已经核对的文档身份、采集代数、单调递增的采样序号与采样时间。位置匹配和 OCR 文本均在本机处理。

PDF 以物理页计算候选。DOCX 允许相邻段落补充证据，同时要求主段落自身匹配。打分使用加权特征覆盖、正文匹配行和中央区域支持。至少两行和 12 个特征，分数达到 0.70、领先 0.15，且相隔至少 600 ms 的两个采样结果一致后，才返回已确认位置。调用方在画面变化、暂停或切换窗口时调用 `Invalidate()`，使旧采样代数失效。

~~~powershell
dotnet restore Minghuo.sln --locked-mode
dotnet build Minghuo.sln -c Release --no-restore
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- artifacts/desktop-check
python -m pytest backend/tests/test_index_features.py -q
~~~

合成测试覆盖中英及增补平面汉字的 Python/.NET 归一化一致性、双页歧义、重复页眉页脚特征、跨文档冲突、缺少身份凭据、位置切换、DOCX 锚点和过期采样。双 Windows 阅读器的真实选窗、WGC 采集与窗口身份识别仍待联调。

## 窗口 OCR 链路

画面输入使用 PNG 和 32×32 灰度缩略图。在当前共享代数中，稳定检测以 4 Hz 采样。达到 1200 ms 的稳定时间后才调用 Tesseract。窗口不可用、画面变化或暂停会撤销当前位置并废弃旧 OCR。OCR 进程仅在本机通过标准输入和输出处理画面，设有 2 秒和 1 MiB 输出上限。TSV 词框合并为正文行并排除边缘工具栏区域。

设置 `MINGHUO_TEST_TESSERACT` 为 Tesseract 5 的可执行文件路径，`MINGHUO_TEST_TESSDATA` 为包含 `chi_sim.traineddata` 与 `eng.traineddata` 的目录，然后运行上面的桌面冒烟测试。测试生成合成双语画面，验证实际 OCR 进程、TSV 行合并以及画面变化、失联、暂停和延迟结果抑制。没有配置这两个变量时，运行 TSV 与会话状态的合成测试。
