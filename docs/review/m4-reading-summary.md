# M4 自动阅读要点验证

确认阅读位置后，桌面端向讲解接口提交文档 ID、索引修订、锚点和请求 ID。客户端等待同一位置的结果。位置失效、切换窗口或暂停会撤销旧要点。窗体以纯文本展示返回内容。

服务端核对安装实例和位置，从已发布的修订获取原文片段。Worker 写入索引时在同一事务写入证据。较早的索引通过有时限的原件解析兼容。服务端向配置的私网 Ollama 提交原文片段和证据 ID，拒绝返回未知证据的模型输出，并从原件片段生成引用。完成的响应可在短期内按请求 ID 重放，Worker 定期清理过期回执。

## 运行与验证

先更新数据库迁移并运行 Worker。在 API 运行环境中配置 `OLLAMA_BASE_URL` 和 `OLLAMA_MODEL`，地址应指向部署环境中的私网模型服务。兼容旧扫描件时，使用 `PARSER_TESSERACT` 指定 API 可访问的 Tesseract。使用合成资料测试，真实模型基线和质量口径以开发规范为准。

~~~powershell
python -m alembic -c backend/alembic.ini upgrade head
python -m pytest backend/tests -q
dotnet run --project desktop/tests/InstallationSmoke -c Release -- artifacts/desktop-check
~~~

测试包含真实 PostgreSQL 权限、修订校验、重放、索引证据、旧索引兼容和伪造证据拒绝。Ollama HTTP 协议使用本机模拟服务验证，模型质量验收需要实际部署模型。主动问答和知识图谱仍待实现。

## 详细讲解与原文出处

在位置已确认时点击「详细讲解」。请求绑定发起时的文档、修订和锚点。阅读位置变化时，旧讲解和出处按钮会撤销。结果分为「原文讲解」「补充解释」和「待确认」。原文讲解须引用当前位置的片段，补充解释和待确认内容无原文出处。

点击「查看出处」可直接打开已验证的 PDF 物理页或 DOCX 段落。窗口只展示纯文本解释，进入出处预览时不向外部阅读器发送操作。

详细讲解复用 `POST /v1/documents/{docId}/explanations`，请求的 `kind` 为 `detail`，主动调用上限为 45 秒。回执绑定请求 ID 和请求类型。测试覆盖类型混用、补充说明伪造引用、其他锚点引用拒绝与模型 HTTP 结构。
