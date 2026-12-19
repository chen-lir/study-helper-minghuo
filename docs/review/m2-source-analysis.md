# M2 原文件上传与索引验收

本轮验收覆盖 PostgreSQL 后端的流式上传、持久队列、PDF/DOCX 解析、扫描 OCR 和索引发布。

## 运行

从仓库根目录安装锁定依赖并更新数据库。API 和 Worker 由独立进程启动，均从运行环境读取 PostgreSQL DSN。

~~~powershell
python -m pip install --require-hashes -r backend/requirements-dev.lock
python -m alembic -c backend/alembic.ini upgrade head
python -m uvicorn minghuo.api.app:create_app --factory --app-dir backend --host 127.0.0.1
~~~

在另一个进程中从 `backend` 运行 Worker。Tesseract 须支持 `chi_sim` 和 `eng`。可用 `--once` 领取并处理一个任务。

~~~powershell
python -m minghuo.worker --tesseract path/to/tesseract.exe
~~~

客户端完成文档预留后，向 `PUT /v1/documents/{docId}/source` 提交原始字节、`Content-Length` 和 `X-Content-SHA256`。成功返回 202。同字节重放返回 200。Worker 发布索引后可请求 `GET /v1/documents/{docId}/index?revision=1`。响应为 gzip，`X-Index-SHA256` 对应解压后的 UTF-8 JSON。

## 验收状态

| 条目 | 当前证据及剩余条件 |
| --- | --- |
| AC-01 | 待验证。需要两个目标版本的已安装桌面应用以及焦点和窗口交互记录 |
| AC-02 | 本机 HTTPS 联调覆盖普通 PDF、双语扫描 PDF 和 DOCX。重开 WPF 资料窗口后可自动恢复分析状态，启用阅读定位与预览入口。手动选文件、确认上传与选择外部阅读窗口待验证 |
| AC-03 | 后端验证摘要错误和断流回滚、重传幂等、加密/空白 PDF 拒绝和 Worker 租约恢复。桌面资料窗口已显示分析失败原因，可重试的失败保留原文档 ID 与重试请求。双 Windows 手工验收待完成 |
| AC-04 至 AC-06 | 待验证。需要阅读器矩阵、桌面定位和真实模型讲解 |
| AC-07 至 AC-08 | 已有解析器物理页和 DOCX 锚点测试。桌面出处预览与阅读位置保持待验证 |
| AC-09 至 AC-11 | 待验证。需要桌面采集生命周期、本机历史与删除、真实网络轨迹 |

测试使用 Windows 11、Python 3.12、PostgreSQL 16.16、Tesseract 5.4.0 及合成样本。配置 `MINGHUO_TEST_DATABASE_URL`、`MINGHUO_TEST_TESSERACT`、`MINGHUO_TEST_OCR_FONT` 和语言数据目录后运行 `python -m pytest backend/tests -q`。

当前 Worker 发布用于定位的文本索引。生产知识图谱、模型质量验收、容器级解析隔离和安装包签名尚待完成。首版发布条件尚未达成。

## Windows 导入客户端

桌面核心的 `DocumentImportClient.InspectAsync` 在本机校验格式、大小与 SHA-256，供界面展示待上传的文件。界面获得同意后，可使用持久化的文档 ID 调用 `ImportAsync`。上传前重新核对文件内容。重试沿用相同文档 ID，已排队的文档会返回当前状态。下载索引时验证解压大小、SHA-256、文档与修订版及引用结构。

~~~powershell
dotnet restore Minghuo.sln --locked-mode
dotnet build Minghuo.sln -c Release --no-restore
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- artifacts/desktop-check
~~~

联调验证需要回环 HTTPS API、后台 Worker、独立 PostgreSQL 16 测试库及合成文档。把测试证书和样本路径传给同一程序。联调用证书验证仅用于测试程序。

~~~powershell
dotnet run --project desktop/tests/InstallationSmoke -c Release --no-build -- --live artifacts/desktop-check https://127.0.0.1:8443 artifacts/test-cert.pem artifacts/synthetic.pdf
~~~

## Windows 上传恢复联调

在有交互桌面的 Windows x64 会话中，使用 PowerShell 7.4 或以上版本和 .NET 10 SDK。先按上文完成锁定还原。准备 Tesseract 5、简体中文和英文语言包。LiveImport 还需 Python 3.12 及锁定的后端开发依赖、PostgreSQL 16 的 bin 目录和中文字体。默认使用微软雅黑，其他字体可通过 `-Font` 指定。下面的示例假定工具在 PATH 或仓库的 artifacts/tools 目录。

~~~powershell
$ocr = @{
    Tesseract = 'artifacts/tools/tesseract/tesseract.exe'
    Tessdata = 'artifacts/tools/tessdata'
}
./scripts/test-windows.ps1 -Profile Native -ArtifactDirectory artifacts/windows @ocr
./scripts/test-windows.ps1 -Profile LiveImport -PostgresBin artifacts/tools/postgres/bin @ocr
~~~

可用 `-Dotnet` 和 `-Python` 指定可执行文件。部分 Windows PostgreSQL 发行版在含中文的路径下初始化 UTF-8 数据库会失败。此时可从指向仓库的临时 ASCII 盘符运行，并使用 ASCII 路径的工具和输出目录。

Native 使用合成窗口验证单窗口采集、真实中英文 OCR、定位和资料切换。LiveImport 在回环地址启动独立数据库、HTTPS API 和 Worker，运行迁移，并生成普通 PDF、双语扫描 PDF 和 DOCX。脚本临时生成数据库口令和测试证书，无需提供线上凭据。完成后清理测试库、临时密钥和样本，在输出目录的本次运行子目录中写入 `live-import.json`，记录样本摘要、用时和删除回执数。

每个用例在上传完成后故意跳过本机状态保存，重新打开 WPF 资料窗口。恢复阶段仅允许注册安装实例和查询原文档状态。程序检查原记录是否进入就绪状态、是否保留选中项，再读取索引、预览首个位置、删除资料并校验电脑上的原件摘要。最终查询数据库，确认每份资料都有删除回执，且文档、原件分块、分析任务、索引和讲解证据均已清除。

DOCX 用例还会在发出 1 MiB 后取消上传，复用原文档 ID 重传，并在窗口首次查询时模拟一次 HTTP 503。对启动时待核对的资料，自动查询失败后分别至少间隔 10 秒、30 秒再试，共最多三轮。已确认仍需上传或尚未预留的资料等待用户点击“继续上传”。用户也可主动刷新状态。

以上用例模拟丢失回执和重开窗口。强制结束操作系统进程、跨机器网络故障、真实阅读器和双 Windows 手工验收需单独验证。

## 原文预览

在资料窗口选中分析就绪的文档，点击「查看原文」并选择位置。PDF 按物理页显示，页标签单独标注。DOCX 按标题路径和段落号显示原文，长段落最多显示前 8192 字符。

接口为 `GET /v1/documents/{docId}/anchors/{anchorId}/preview?revision=1`。服务核对安装实例、文档状态、修订版和索引位置。PDF 返回 PNG，DOCX 返回段落 JSON。响应禁止缓存，渲染前后均检查访问权限。客户端仅在打开预览时请求一个位置。

## 分析重试

资料窗口会显示分析失败的原因。解析超时、OCR 暂不可用或 Worker 重试用尽时，可选中文档并点击「重试分析」。服务复用已保存的原件。文档无效、加密、超限或原件校验异常时，窗口显示相应失败状态。

API 使用 `POST /v1/documents/{docId}/retry` 和 JSON 字段 `requestId`。相同请求重放返回原响应，状态变化以文档查询为准。本地 SQLite 持久化未确认的请求 ID，程序重启后可继续使用。更新 API 前先运行 `alembic upgrade head`，客户端在打开资料库时更新本机 schema。
