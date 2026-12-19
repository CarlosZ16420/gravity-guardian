# Gravity Guardian

Antigravity 提出并执行工具请求，固定版本的 Codex Native Guardian 负责审核，默认使用 Codex Reviewer（`codex-auto-review / low`）。插件将真实的用户指令、适用项目规则、权限快照和待审动作交给 Guardian，并在放行前再次核对动作和授权。

在面板「偏好设置」可即时切换审核模型与思考强度（`low / medium / high / xhigh / max`），通过「管理模型…」添加或删除自定义模型。内置模型为 Luna 和 Codex Reviewer。删除当前选中的自定义模型时，恢复 Codex Reviewer / low。模型沿用本机 Codex 登录，可用性取决于当前账号。切换从下一次审核生效。

命令行也支持 `set-model --model <id> --effort <level>`、`add-model --id <id> [--name <名称>]`、`remove-model --id <id>`，可加 `--config <approval.json 路径>`。设置原子保存并通知运行中的服务。修复和升级保留已保存的模型、思考强度和自定义模型列表。

模型允许返回 `auto_approve`；模型拒绝时保留原始反馈，其中 `user_authorization` 为 `high` 或 `medium`（高或中等授权）的拒绝，无论风险级别（含 `critical`），默认转为 Antigravity 原生人工确认（`force_ask`，可通过 `escalateAuthorizedDenials` 关闭）。额度耗尽、限流、超时和接口故障单独记录。原生审核按固定上游策略在同一截止时间内最多尝试三次；一次尝试可能包含多次推理提交。未知或无效的用量不会改变审批结果。

精确匹配的普通问答和已验证的无执行副作用操作可直接交给原生权限规则，不等待模型队列。可选地在配置或命令行开启更宽松的本地委派规则（默认全部关闭，均交回原生权限规则且保留原生 `ask`/`deny` 约束）：`set-mcp-bypass --enabled <true|false>`（`bypassMcpReview`）、`add-mcp-allow --pattern <模式>` / `remove-mcp-allow --pattern <模式>`（`mcpAllowlist`，支持精确工具名、通配符、`server` 前缀及 `server/tool`）、`set-workspace-write-delegation --enabled <true|false>`（`delegateWorkspaceWrites`，仅限工作区内非敏感路径）、`set-sandboxed-command-delegation --enabled <true|false>`（`delegateSandboxedCommands`，需开启默认沙盒模式且仍受 PWS 误删熔断保护）以及 `set-web-search-delegation --enabled <true|false>`（`delegateWebSearch`）。受宿主硬编码询问保护的非密钥目录（如工作区 `.cache` 读写与 `.git`、`.vscode` 只读）在审批服务与接管开启期间默认交由 Guardian 逐次审核，暂停接管、停止服务、关闭开关或卸载时自动回收原生授权。新动作不会继承其他请求的拒绝。技术失败的原生 `ask` 交接默认关闭，等待实际 Antigravity 验收。

通过 Windows 面板安装，或在项目根目录运行 `scripts/Install.ps1`。更新前退出 Antigravity，可用 `-PlanOnly -ReviewMode Preserve` 核对安装范围并保留当前权限模式。安装后可用 `scripts/Doctor.ps1` 核对实际运行版本。
