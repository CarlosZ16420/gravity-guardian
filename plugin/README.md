# Gravity Guardian

Antigravity 提出并执行工具请求，固定版本的 Codex Native Guardian 负责审核，默认使用 Codex Reviewer（`codex-auto-review / low`）。插件将真实的用户指令、适用项目规则、权限快照和待审动作交给 Guardian，并在放行前再次核对动作和授权。

在面板「偏好设置」可即时切换审核模型与思考强度（`low / medium / high / xhigh / max`），通过「管理模型…」添加或删除自定义模型。内置模型为 Luna 和 Codex Reviewer。删除当前选中的自定义模型时，恢复 Codex Reviewer / low。模型沿用本机 Codex 登录，可用性取决于当前账号。切换从下一次审核生效。

命令行也支持 `set-model --model <id> --effort <level>`、`add-model --id <id> [--name <名称>]`、`remove-model --id <id>`，可加 `--config <approval.json 路径>`。设置原子保存并通知运行中的服务。修复和升级保留已保存的模型、思考强度和自定义模型列表。

模型允许返回 `auto_approve`；模型拒绝时保留原始反馈，其中 `user_authorization` 为 `high` 或 `medium`（高或中等授权）的拒绝，无论风险级别（含 `critical`），默认转为 Antigravity 原生人工确认（`force_ask`，可通过 `escalateAuthorizedDenials` 关闭）。额度耗尽、限流、超时和接口故障单独记录。原生审核按固定上游策略在同一截止时间内最多尝试三次；一次尝试可能包含多次推理提交。未知或无效的用量不会改变审批结果。

精确匹配的普通问答和已验证的无执行副作用操作可直接交给原生权限规则，不等待模型队列。无工作区时，联网搜索等操作仍可送审。子代理仅在祖先会话以一条可验证时间的用户任务开始、没有其他用户消息且各层系统委派记录完整时继承该任务。委派内容作为范围限制送审，不能扩大用户授权。后续用户消息（包括撤回）会停止继承。

以下委派默认关闭。启用后，符合条件的操作跳过 Guardian 模型审核，仍受原生 `ask` / `deny` 约束。会话缺少可验证任务或请求无法绑定时，这些开关不生效。

- `set-mcp-bypass --enabled <true|false>`（`bypassMcpReview`）覆盖所有 MCP 工具。只需部分工具时用 `add-mcp-allow --pattern <模式>` 或 `remove-mcp-allow --pattern <模式>` 管理 `mcpAllowlist`。直接注册的工具用完整名称（如 `mcp_foo_lookup`），`mcp_foo_*` 也会匹配 `mcp_foo_bar_lookup`。有独立服务器字段时用 `server` 或 `server/tool`，两段分别匹配，支持 `*` 和 `?`。服务器名以 `mcp_` 开头时用 `server/*`。
- `set-workspace-write-delegation --enabled <true|false>`（`delegateWorkspaceWrites`）仅适用于工作区非敏感路径的结构化写入。`AGENTS.md` 和 `AGENTS.override.md` 仍需审核。
- `set-sandboxed-command-delegation --enabled <true|false>`（`delegateSandboxedCommands`）适用于默认终端沙盒开启、工作目录在工作区内、未绕过沙盒的非后台命令。**不限命令内容**，包括可以修改文件的脚本。已启用的 PWS 误删保护仍优先执行。
- `set-web-search-delegation --enabled <true|false>`（`delegateWebSearch`）适用于 `search_web`，包括无工作区会话。

受宿主硬编码询问保护的非密钥目录（如工作区 `.cache` 读写与 `.git`、`.vscode` 只读）在审批服务与接管开启期间默认交由 Guardian 逐次审核，暂停接管、停止服务、关闭开关或卸载时自动回收原生授权。新动作不会继承其他请求的拒绝。技术失败的原生 `ask` 交接默认关闭，等待实际 Antigravity 验收。

通过 Windows 面板安装，或在项目根目录运行 `scripts/Install.ps1`。更新前退出 Antigravity，可用 `-PlanOnly -ReviewMode Preserve` 核对安装范围并保留当前权限模式。安装后可用 `scripts/Doctor.ps1` 核对实际运行版本。
