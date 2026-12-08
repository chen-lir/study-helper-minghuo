# M2 文档预留验证

已注册的安装实例可以预留独立的文档记录。安装身份从请求凭据解析，所有文档查询和写入都限定在该身份下。

| 接口 | 行为 |
| --- | --- |
| `PUT /v1/documents/{docId}` | 验证元数据和同意版本后预留记录，返回 201。同值重放返回 200，元数据不同返回 409 |
| `GET /v1/documents` | 返回当前安装实例的文档，支持 `limit` 和 `cursor` |
| `GET /v1/documents/{docId}` | 返回文档状态及 ETag，匹配 `If-None-Match` 时返回 304。当前实例无相应记录时返回 404 |

运行前更新数据库迁移。按 [安装实例验证](m1-installation-registry.md) 配置测试库后，在仓库根目录运行以下命令。

~~~powershell
python -m alembic -c backend/alembic.ini upgrade head
python -m ruff check backend
python -m pytest backend/tests -q
~~~

本次验证使用 PostgreSQL 16.16，覆盖同 ID 跨实例隔离、同值及冲突重放、分页、ETag、错误凭据和请求体大小限制。预留记录状态为 `awaiting_upload`。原文件上传和后台分析将由后续接口处理。
