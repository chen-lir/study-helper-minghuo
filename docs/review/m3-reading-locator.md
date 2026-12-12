# M3 本机阅读定位验证

## 切换阅读窗口

阅读浮层列出候选应用的进程名和窗口标题。打开新资料窗口后，可点击「刷新窗口」。共享中或暂停时点击「切换窗口」，明惑会停止旧会话并清除当前定位、要点及详情。选择新窗口后，需再次点击「确认共享」。同一资料的问答草稿和待重试问题会保留。

WPF 冒烟测试使用合成窗口，检查选择后等待确认、共享时锁定选择、切换后回到空闲状态，以及刷新列表时清除旧位置并保留草稿。

桌面定位器接收已验证的文档索引、OCR 正文行及其纵向位置。输入还需携带已经核对的文档身份、采集代数、单调递增的采样序号与采样时间。位置匹配和 OCR 文本均在本机处理。

PDF 以物理页计算候选。DOCX 允许相邻段落补充证据，同时要求主段落自身匹配。打分使用加权特征覆盖、正文匹配行和中央区域支持。至少两行和 12 个特征，分数达到 0.70、领先 0.15，且相隔至少 600 ms 的两个采样结果一致后，才返回已确认位置。调用方在画面变化、暂停或切换窗口时调用 `Invalidate()`，使旧采样代数失效。

~~~powershell
dotnet restore Minghuo.sln --locked-mode
dotnet build Minghuo.sln -c Release --no-restore
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- artifacts/desktop-check
python -m pytest backend/tests/test_index_features.py -q
~~~

合成测试覆盖中英及增补平面汉字的 Python/.NET 归一化一致性、双页歧义、重复页眉页脚特征、跨文档冲突、缺少身份凭据、位置切换、DOCX 锚点和过期采样。WGC 原生采集已通过 Windows 11 合成窗口测试。资料窗口已接入 WGC 和本机定位。双 Windows 阅读器实机矩阵、真实文件路径识别与发布性能仍待验收。

## 窗口 OCR 链路

画面输入使用 PNG 和 32×32 灰度缩略图。在当前共享代数中，稳定检测以 4 Hz 采样。达到 1200 ms 的稳定时间后才调用 Tesseract。窗口不可用、画面变化或暂停会撤销当前位置并废弃旧 OCR。OCR 进程仅在本机通过标准输入和输出处理画面，设有 2 秒和 1 MiB 输出上限。TSV 词框合并为正文行并排除边缘工具栏区域。

设置 `MINGHUO_TEST_TESSERACT` 为 Tesseract 5 的可执行文件路径，`MINGHUO_TEST_TESSDATA` 为包含 `chi_sim.traineddata` 与 `eng.traineddata` 的目录，然后运行上面的桌面冒烟测试。测试生成合成双语画面，验证实际 OCR 进程、TSV 行合并以及画面变化、失联、暂停和延迟结果抑制。没有配置这两个变量时，运行 TSV 与会话状态的合成测试。

## 原生单窗口采集

候选列表包含可见的非工具窗口，并排除本程序窗口与系统桌面。采集核心记录 HWND、PID 和进程启动时间，在启动和取帧前后核对窗口身份。采集使用 Windows Graphics Capture 的 `CreateForWindow` 与无调度器帧池。保留系统共享边框，禁用光标捕获。

原型使用 `SoftwareBitmap` 从 D3D 表面读回画面，在内存中生成最长边不超过 1920 像素的 PNG 和 32×32 灰度缩略图。该读回方案的性能及与专用 staging texture 的取舍仍需在双 Windows 验收环境实测。[单窗口 API](https://learn.microsoft.com/en-us/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow) · [SoftwareBitmap 读回](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.imaging.softwarebitmap.createcopyfromsurfaceasync)

在 Windows 桌面会话中运行以下命令。验证程序只捕获它创建的合成窗口，检查真实像素、尺寸变化、释放后重新采集与关闭窗口后的停止行为。捕获结果仅在内存中检查。

~~~powershell
dotnet run --project desktop/tests/InstallationSmoke -c Release -- --wgc
~~~

## 从资料窗口开始阅读定位

配置 `MINGHUO_TESSERACT` 与 `MINGHUO_TESSDATA`，或将运行资源放在应用目录下的 `tesseract`。载入已分析文档后，点击「阅读定位」，选择外部阅读窗口并点击「确认共享」。阅读控制窗显示匹配状态和当前位置，可暂停、恢复或结束。恢复沿用已确认的同一窗口。切换窗口需要重新选择和确认。

标题和 OCR 文字仅在本机检查。当前先核对阅读器进程及文件名，再用 OCR 和文档索引核对位置与跨文档冲突。阅读器标题没有文件名或存在同名资料时，定位保持未确认。同一窗口切换资料后会撤销已显示的位置。使用已配置的私网模型服务时，可在阅读控制窗查看有原文证据的自动要点。[自动阅读要点验证](m4-reading-summary.md)

`--wgc` 冒烟测试在合成窗口中绘制文本，验证 WGC、OCR 与定位之间的接线，并替换窗口标题检查旧位置失效。设置测试用 Tesseract 路径时使用真实 OCR。
