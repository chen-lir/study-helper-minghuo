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
| AC-02 | 后端通过普通 PDF、双语扫描 PDF 和 DOCX 上传至可下载索引。桌面导入、浮层状态和选择阅读窗口待验证 |
| AC-03 | 后端验证摘要错误和断流回滚、重传幂等、加密/空白 PDF 拒绝和 Worker 租约恢复。桌面错误与主动重试待验证 |
| AC-04 至 AC-06 | 待验证。需要阅读器矩阵、桌面定位和真实模型讲解 |
| AC-07 至 AC-08 | 已有解析器物理页和 DOCX 锚点测试。桌面出处预览与阅读位置保持待验证 |
| AC-09 至 AC-11 | 待验证。需要桌面采集生命周期、本机历史与删除、真实网络轨迹 |

测试使用 Windows 11、Python 3.12、PostgreSQL 16.16、Tesseract 5.4.0 及合成样本。配置 `MINGHUO_TEST_DATABASE_URL`、`MINGHUO_TEST_TESSERACT`、`MINGHUO_TEST_OCR_FONT` 和语言数据目录后运行 `python -m pytest backend/tests -q`。

当前 Worker 发布用于定位的文本索引。生产知识图谱、模型质量验收、容器级解析隔离和安装包签名尚待完成。首版发布条件尚未达成。
