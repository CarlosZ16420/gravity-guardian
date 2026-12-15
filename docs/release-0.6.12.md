# Gravity Guardian v0.6.12

本次更新新增 Orca 与 CLI-only 环境兼容、可折叠的「应用与插件」配置区，以及分宿主独立接管开关。提供 Standalone、Lite 和 Portable 三种 Windows x64 分发包。

- **Orca 与 Antigravity CLI 动态会话目录支持**：新增 `transcriptRootPatterns`（默认包含 `%APPDATA%\orca\agy-sessions\*\brain`），通过单一路径段通配符 `*`、重解析点校验与所有权绑定支持 Orca 动态会话目录；同时支持仅含 `plugins`、不含 `userSettings` 的 CLI `config.json`（含受保护目录委托及卸载/回滚自动清理）。
- **「应用与插件」默认折叠并新增 Orca 配置**：界面与「偏好设置」保持一致，默认折叠显示当前检测到的宿主；展开后可独立查看与修改 `Antigravity` 和 `Orca` 路径，全面兼容仅 Antigravity、仅 Orca 或双宿主共存而无报错，并在仅 Orca 环境下自动将顶部按钮与托盘菜单适配为「启动 Orca」。
- **分宿主独立接管开关**：在 `Antigravity` 与 `Orca` 标题行内分别新增接管开关（默认均开启），`更改…` 按钮统一对齐至第二行路径旁。关闭单个宿主接管后，对应宿主的 `review` / `session` / `post` Hook 直接旁路放行且不写入审核日志；当任一宿主关闭接管时自动撤销共享 `config.json` 的受保护目录委托，避免未接管宿主保留宽松授权。
- **诊断与脚本增强**：`Doctor.ps1`、`Install.ps1` 与 `Portable.ps1` 同步支持 `-OrcaPath`、动态会话目录匹配数统计与 `Host takeover (Antigravity/Orca)` 状态展示。

Standalone 自带 .NET 运行时，Lite 使用系统 x64 .NET 10，Portable 自带运行时并将配置和审批数据保存在解压目录。下载后可用 `checksums.sha256` 校验 ZIP。升级前请完全退出 Antigravity。Portable 操作见[免安装版说明](https://github.com/CarlosZ16420/gravity-guardian/blob/v0.6.12/docs/portable.md)。
