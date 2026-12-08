# M1 安装实例注册验证

后端使用 PostgreSQL 16。注册端点为 `PUT /v1/installations/{installId}`。调用方发送小写 UUID、同值的 `X-Installation-Id`、以小写十六进制编码的 32 字节随机 bearer，以及空请求体。首次创建返回 201，同凭据重放返回 200。不匹配或已撤销的凭据返回 401。数据库只保存按安装实例计算的 HMAC 摘要。

## 运行与验证

为 API 进程提供 PostgreSQL DSN `DATABASE_URL`，驱动使用 `postgresql+psycopg`。变量 `TOKEN_PEPPER` 使用 32 字节随机值的小写十六进制表示。真实值通过运行环境注入。

~~~powershell
python -m pip install --require-hashes -r backend/requirements-dev.lock
python -m alembic -c backend/alembic.ini upgrade head
python -m uvicorn minghuo.api.app:create_app --factory --app-dir backend --host 127.0.0.1
~~~

健康检查路径为 `/v1/health/live` 与 `/v1/health/ready`。运行测试时，将 `MINGHUO_TEST_DATABASE_URL` 指向专用 PostgreSQL 16 测试库。测试账户需具备创建 schema 的权限。用例为本次运行创建临时 schema，并在结束时清理。

~~~powershell
python -m ruff check backend
python -m pytest backend/tests -q
~~~

本次交付覆盖安装实例注册、凭据核验、迁移和健康检查。公网部署还需接入 TLS 和按 IP 限流。桌面端 DPAPI、文档接口及跨实例资源访问随对应模块实现。
