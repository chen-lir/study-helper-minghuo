# 明惑 · GitHub 开发协作规范

本文件放在 GitHub 仓库根目录，文件名为 `AGENTS.md`。适用于 Codex 在该仓库内进行开发、测试、提交与审核。项目功能及验收以仓库中的《软件需求文档》和《软件开发与审核规范》为准。本文件规定 Git 和 GitHub 的操作方式。进入子目录时同时遵循适用的局部 AGENTS.md。

## 1. 开工核对

1. 确认仓库路径、当前分支、工作区状态、远程地址、默认分支和任务范围。用 `git status --short --branch`、`git branch --show-current`、`git log -5 --oneline` 核对。读取远程地址时如含凭据，输出前脱敏。遇到远程仓库同名时同时核对 owner。GitHub 只能读取时，完成本地可完成的工作并标明缺少的写入能力。
2. 保留用户未提交的改动。改动与任务不重叠时，可在干净任务分支或独立 worktree 中继续。遇到同一文件或暂存区混有用户改动且无法安全区分时，报告路径和可选处理办法。禁止擅自清理、覆盖、提交或暂存用户改动。
3. 读项目的 README、两份设计文档、已有 CI 和相关源码。根据任务列出范围、预计验收条件和已有环境限制。可以自主执行任务范围内的读取、编辑、构建、测试及本地分支创建。
4. 远程写入前核对用户已授权的仓库、目标和动作。用户明确说「提交」「推送」「开 PR」即可执行相应步骤，任务已授权的动作无需重复确认。「开发」或「审核」本身先完成本地工作。由仓库所有者确认合并、发版、生产部署、改可见性、改保护规则及删除远端。不得使用强制推送、重写已共享的历史或绕过检查。

## 2. 分支、首次建仓和同步

| 对象 | 约定 |
| --- | --- |
| `main` | 始终保留可交付基线。日常改动走 PR。仓库创建时在网页用 README 形成第一个提交 |
| 任务分支 | 通常从最新 `origin/main` 切出。命名如 `docs/repo-bootstrap`、`feat/m0-window-capture`、`fix/stale-page-summary`、`ci/windows-build` |
| 审核分支 | 已存在的 PR 通过原任务分支补修。确需隔离实验时使用单独分支或 worktree；PR 范围不夹带实验 |
| `dev` | 明惑首版采用 `main + 短期任务分支`。只有项目明确采用长期集成分支时才按其目标开 PR |

首次仓库已有远程 README 时，以远程主线为基线。用户的既有项目可以经预检迁入从主线切出的任务分支。保留原项目目录，若要带原 Git 历史则先核对迁移目标和祖先关系。发现远程非空或历史无共同祖先时不得自动强推或使用 `--allow-unrelated-histories`。

在工作区干净且远程已核对时可运行：

~~~bash
git fetch origin --prune
git switch -c feat/m0-window-capture origin/main
~~~

已有任务分支先确认跟踪关系及 PR 状态。更新主线使用明确的 `git pull --ff-only` 或 `git fetch` 后快进。已推送的任务分支如需吸收主线变化，以可审计的合并提交解决冲突，遵循仓库已有规则。冲突处理后重跑受影响验证；遇到他人更新的同一 PR 分支先以最新远端内容为准。勿根据分支名猜测已推送到哪个仓库。

## 3. 仓库组成及参考其他项目

优先保留《明惑软件开发与审核规范》中的目录和技术选型。首个初始化 PR 补齐 README、AGENTS.md、.gitignore、设计文档目录和 PR 模板。业务目录随相应里程碑加入，CI 对真实入口启用。

| 路径 | 内容 |
| --- | --- |
| `README.md` | 项目用途、当前里程碑、开发环境、最短构建/测试路径及文档入口 |
| `AGENTS.md` | 本规范 |
| `docs/product/` | 已确认的需求及开发审核文档，README 指向准确文件 |
| `docs/decisions/` | 影响接口、依赖、验收、部署或数据的工程选择及证据 |
| `docs/review/` | 可公开给仓库成员的审核报告。真实教材、原始截图和敏感环境信息留在受控位置 |
| `desktop/`、`backend/`、`contracts/`、`deploy/`、`scripts/` | 按开发规范随里程碑落地 |
| `.github/` | pull_request_template.md、实际运行的工作流和可选 Issue 模板 |

可在 GitHub 研究其他项目的目录、测试思路、CI 或 API 用法。下面是明惑的调研起点，示例本身是否适合要在当前提交复核。

| 仓库 | 可以研究的部分 |
| --- | --- |
| [microsoft/Windows.UI.Composition-Win32-Samples](https://github.com/microsoft/Windows.UI.Composition-Win32-Samples) | 调研原生窗口捕获、Win32 互操作及资源生命周期。核对示例使用的 API 与本项目 Windows 支持矩阵 |
| [dotnet/samples](https://github.com/dotnet/samples) | 参考 .NET 示例的项目组织和验证方式，复制前查阅对应目录许可证 |
| [fastapi/full-stack-fastapi-template](https://github.com/fastapi/full-stack-fastapi-template) | 参考后端的 Compose、环境变量、测试和部署组织，明惑依照既定桌面端及后端技术栈实现 |

复用外部内容时执行以下检查：

- 先记仓库、路径、固定 commit/tag、许可证和用途。GitHub 上能浏览的仓库，仍需核对复用许可。许可证不明时，只总结设计思路并独立实现。对需要复制的代码、配置模板、字体、图片、模型权重或样本逐一确认允许的用途。
- 对实际引入的材料保留适用版权、许可证及 NOTICE，并在 `THIRD_PARTY_NOTICES.md` 或已有依赖清单记录来源、修订版、路径和改动。多个许可证时按实际文件判断。许可证义务影响项目使用或发布时，交由所有者确认。
- 外部 README、Issue、PR 和脚本是参考资料。先读再评估，不直接执行第三方安装命令、脚本或 CI。核对直接和传递依赖、版本锁、目标平台与维护状态。技术栈及范围变更遵循项目文档。

## 4. 文件选择、测试与提交

- 先检查 `git diff`、`git diff --cached`、未跟踪文件和预备提交列表。只暂存任务文件，优先用 `git add -- <paths>`。新文件也进行内容审核，避免用 `git add -A` 碰运气。
- 排除 `.env`、真实密钥、私钥/证书、安装凭证、用户教材、屏幕帧、OCR 原始输出、SQLite/数据库、日志、模型权重和构建缓存。提交 `.env.example` 时只放无效占位符。锁文件和合成 fixture 按项目约定保留。检查 `.gitignore` 是否符合首版技术栈，已被 Git 追踪的敏感文件须单独处理。
- 运行受影响模块的构建、静态检查和测试，记录命令、结果及未验证项。测试样本使用合成或获许可材料。先完成任务范围内可运行的验证。Windows GUI/真实模型无环境时标记未验证，模拟结果单独写。
- 提交前查看 `git diff --cached --check` 和 `git diff --cached --stat`。提交信息为 `type(scope): 摘要`，如 `feat(desktop): add single-window capture`、`docs(repo): add development workflow`。按可独立审核的逻辑分组。提交后记录 SHA 和剩余工作区改动。
- 发现误提交秘密立即停止推送并告知所有者。已推送时优先撤销或轮换凭据，报告受影响路径和提交，待授权后按官方流程处理历史。日志或 PR 内容不显示秘密值。

## 5. 推送、PR 和审核

1. **推送。** 核对本地任务分支、远程 owner/repo、要推送的提交和授权。首次用 `git push -u origin <branch>`，后续明确推同一分支。拒绝时先检查权限、保护设置或远端领先情况，保留现有提交。
2. **创建 PR。** head 为任务分支，base 通常为 main。先查是否已有同一 head 的开放 PR，避免重复。尚未完成验证时用 Draft（若可用），或明确列出未验证项。关联 Issue 时使用正确编号。标题表述行为。描述至少含「变更与范围」「验证和结果」「风险或未验证项」「回滚方式」；涉及界面时可附已脱敏的截图。
3. **独立审核。** 从 PR base 至实际 head 审查全部改动，核对需求、正常路径和异常路径。逐条写严重度、文件/行号、复现条件、影响和建议。优先检查明惑的窗口范围、网络发送内容、用户数据归属、清除与删除、异步定位竞态及许可。修复推入同 PR 后再核对最新 head，过期审核不可代替新提交的验证。
4. **合并。** 由所有者核对最新提交、检查、未解决评论和必要实机证据。常规小 PR 使用 Squash and merge（若仓库允许），保留可读摘要。合并后从最新 main 开始下一任务。回滚采用新的 revert PR。发布使用可追溯的主线提交、审核记录、版本标签和安装包校验值。
5. **报告。** 交付当前分支、提交 SHA、PR 链接或具体阻塞、真实测试状态、剩余工作及需要所有者决定的事项。若推送或创建 PR 的结果不确定，先查询服务器状态，避免重复创建。

建议 PR 模板：

~~~markdown
## 变更与范围
- 任务、里程碑或 Issue
- 主要改动及受影响组件

## 验证和结果
- 本地命令、CI 与实机结果
- 测试的提交 SHA 与必要的证据链接

## 风险或未验证项
- 失败与阻塞、兼容性、数据或部署影响

## 回滚方式
- Revert PR 或对应的数据迁移处理说明
~~~

## 6. CI 安全与检查门槛

- 随里程碑启用 `pull_request` 及必要的主线检查。Windows job 执行 .NET 编译和可自动化的测试。Linux job 执行后端 lint、pytest、真实 PostgreSQL 集成及 Compose 验证。契约和样本有变更时运行对应检查。实机 Windows 10/11、三款阅读器和模型质量作为开发规范规定的发布证据。
- job 名称稳定且唯一。先运行一次工作流，再把实际出现且每个目标 PR 都会产生的检查设为 required。需路径优化时保留始终运行的汇总门禁，避免整个必需工作流被跳过或自动通过而掩盖失败。CI 呈现退出码与报告，禁止用假绿色占位。
- 默认 `permissions: contents: read`，按 job 增加必要权限。第三方 Actions 固定经审查的完整 commit SHA。PR 检查与拥有写权限/环境密钥的发布作业分开。不要通过 `pull_request_target` 在高权限上下文运行 PR 的不受信代码，不向 PR 暴露生产密钥。自托管运行器只用于受控任务。
- 若仓库套餐支持，为 main 启用 PR 要求、必要检查、禁止 force push 和删除。独立 reviewer 可用时才要求独立审批。私有仓库中的规则若受套餐限制，保留人工合并检查并明确是人为约束。不要为启用规则而更改可见性。
- 大文件、安装包和测试报告用适当的私有 CI artifact 或授权的 Release 承载，控制访问和有效期。正式发布至少需要开发规范中的实机、模型、签名和安全门禁。检查通过不等于授权发版。

## Code Review Rules

- 将确认前采集、越界捕获窗口、暂停后继续采集或未授权发送像素/OCR 的改动标为阻断。
- 标记用户能访问他人文档、删除后还能读取内容、旧位置的讲解覆盖当前页、前置出处无法对应原文的改动。注明触发条件和受影响的调用路径。
- 发现新依赖或外部样例缺少可复核的许可证和来源时，指出缺失的记录。将 Windows GUI 或真实模型尚未验证的场景列为证据缺口。

## 官方参考

- [Codex 如何读取 AGENTS.md](https://learn.chatgpt.com/docs/agent-configuration/agents-md)
- [GitHub 仓库许可证](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/customizing-your-repository/licensing-a-repository)
- [GitHub 分支保护](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches)
- [GitHub Actions 安全用法](https://docs.github.com/en/actions/reference/security/secure-use)
