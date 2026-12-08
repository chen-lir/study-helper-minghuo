# M3 本机阅读定位验证

桌面定位器接收已验证的文档索引、OCR 正文行及其纵向位置。输入还需携带已经核对的文档身份、采集代数、单调递增的采样序号与采样时间。位置匹配和 OCR 文本均在本机处理。

PDF 以物理页计算候选。DOCX 允许相邻段落补充证据，同时要求主段落自身匹配。打分使用加权特征覆盖、正文匹配行和中央区域支持。至少两行和 12 个特征，分数达到 0.70、领先 0.15，且相隔至少 600 ms 的两个采样结果一致后，才返回已确认位置。调用方在画面变化、暂停或切换窗口时调用 `Invalidate()`，使旧采样代数失效。

~~~powershell
dotnet restore Minghuo.sln --locked-mode
dotnet build Minghuo.sln -c Release --no-restore
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- artifacts/desktop-check
python -m pytest backend/tests/test_index_features.py -q
~~~

合成测试覆盖中英及增补平面汉字的 Python/.NET 归一化一致性、双页歧义、重复页眉页脚特征、跨文档冲突、缺少身份凭据、位置切换、DOCX 锚点和过期采样。桌面的真实选窗、画面稳定检测、OCR 输入与定位器的联调，以及双 Windows 阅读器验收仍待完成。
