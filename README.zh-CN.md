<div align="center">
<img src="src/AgApproval.Panel/assets/icon.svg" alt="Gravity Guardian 图标" width="88">

# Gravity Guardian

### 审批有依据，工作少打断。

Windows 上的 Antigravity 工具审批助手，内置 Codex Native Guardian。

![Source version](https://img.shields.io/badge/source-0.6.13-0071e3?style=flat-square)
![Windows x64](https://img.shields.io/badge/Windows-x64-172a47?style=flat-square)
![Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-26735d?style=flat-square)

**[下载 Windows 版](https://github.com/CarlosZ16420/gravity-guardian/releases/latest)** · [English](README.md) · [反馈问题](https://github.com/CarlosZ16420/gravity-guardian/issues)

[本次更新](#本次更新) · [快速开始](#快速开始) · [功能特性](#功能特性) · [常见问题](#常见问题) · [开发与开源](#开发与开源)

</div>

Antigravity 发起工具请求后，Guardian 结合你的指令与项目规则进行审核，再由 Antigravity 在原生权限约束下执行。**插件运行无需额外安装 Codex CLI。**

[![审批总览：接管开关、用量、缓存命中率和估算费用，数据为演示值](assets/readme/panel-showcase.zh-CN.png)](assets/readme/panel-showcase.zh-CN.png)

> 对应 **0.6.13 源码**，界面截图为演示数据。安装包以 [Releases](https://github.com/CarlosZ16420/gravity-guardian/releases/latest) 为准。

[0.6.13](docs/release-0.6.13.md) 支持无工作区会话、受限的子代理任务继承、可选委派和更新重试。沙盒命令委派默认关闭，开启后符合条件的命令跳过模型审核，不限命令内容。

## 本次更新

- **Orca 兼容与分宿主接管控制**。0.6.12 支持 Orca 与 Antigravity CLI 动态会话目录（`transcriptRootPatterns`）及无 `userSettings` 的 CLI 配置；面板「应用与插件」改为默认折叠展开样式并新增 Orca 配置，可分别开关 Antigravity 与 Orca 接管状态，兼容单宿主或双宿主共存。[0.6.12 发布说明](docs/release-0.6.12.md)
- **无人值守模式**。0.6.11 新增默认关闭的无人值守开关：需要人工确认的操作自动拒绝，提示模型继续其他独立工作，保留原始审核原因。[0.6.11 发布说明](docs/release-0.6.11.md)
- **审核模型与思考强度即时切换**：新配置默认 `Codex Reviewer`（`codex-auto-review / low`）。在「偏好设置」可选择 `Codex Reviewer`、`ChatGPT 6.0 Luna` 或自定义模型，并调整 `low / medium / high / xhigh / max` 思考强度，下一次审核生效；升级保留已有设置，删除当前自定义模型会恢复默认。
- **PWS 误删保护（默认开启）**：纯 C# 本地预检（`<1 ms`、0 Token、不调用模型），在模型审核前拦截跨 Shell 递归删除（含 CMD `rd`、`rmdir`、`del`、`erase /s` 及紧贴写法）、未展开动态路径递归删除、盘符 / 共享根目录及其直属 `* / *.*` 目标，正常命令零误伤。开关位于「偏好设置 → PWS误删保护」。
- **更新进度与结果保留**：面板实时显示更新步骤，重启后保留结果（含失败原因与回滚状态）。
- **Portable 中文路径与超时保护**：Windows PowerShell 读取服务状态明确采用 UTF-8 以保留中文路径；查询卡死超过 30 秒自动终止并报错。
- **原生会话管理**：通过 `ag-guardian-v5` 协议按所选模型与思考强度管理审核会话复用与轮换。详情见 [0.6.9 发布说明](docs/release-0.6.9.md)。

[![Gravity Guardian 更新前后 PWS 防误删拦截对比](assets/readme/destructive-fuse-comparison.zh-CN.png)](assets/readme/destructive-fuse-comparison.zh-CN.png)

## 快速开始

1. 在 Windows x64 上至少打开一次 Antigravity，并在同一 Windows 用户下登录 Codex（账号需有权使用 `codex-auto-review`）。
2. 下载发行 ZIP，对照 `checksums.sha256` 校验后，**完整解压到可写文件夹**。
3. 完全退出 Antigravity，打开 `GravityGuardian.exe`，点击 **「连接 / 修复连接」**（Portable）或 **「安装 / 修复插件」**（Standalone / Lite），完成后重新打开 Antigravity。

| 包型 | 文件名特征 | 说明 |
| --- | --- | --- |
| **Portable 免安装版** | `-portable-` | 自带运行时；程序、配置和审批数据保存在解压目录。[使用说明](docs/portable.md) |
| **Standalone** | 无后缀 | 自带运行时；将插件和数据安装到当前用户目录。 |
| **Lite** | `-lite-` | 复用系统 x64 .NET 10（缺失可执行 `winget install Microsoft.DotNet.Runtime.10 --architecture x64`）。 |

> 连接、切换包型或升级前，请先完全退出 Antigravity。

<details>
<summary>查看免安装版界面</summary>

[![免安装版：连接与断开入口，数据为演示值](assets/readme/portable-showcase.zh-CN.png)](assets/readme/portable-showcase.zh-CN.png)

</details>

## 功能特性

| 功能 | 说明 |
| --- | --- |
| **按上下文审核** | 由选中的模型审核工具请求，向 Antigravity 返回结论与拒绝原因。 |
| **已授权拒绝转确认** | 高或中等授权的请求被模型拒绝时，无论风险级别（含 critical），默认转为 Antigravity 原生人工确认。 |
| **随时暂停接管** | 托盘面板一键开关，新请求立即交回 Antigravity 原生权限规则。 |
| **审批用量统计** | 查看今日、近 7 日及自定义日期的审批次数、Token、缓存命中率与估算费用。 |
| **面板集中管理** | 安装修复、凭据检测、日志开关与清理、受保护目录委派审核、校验更新包。 |

> 模型审核会向 Codex 服务发送所需上下文。详细日志默认关闭；费用为可配置估算。

## 常见问题

<details>
<summary>有 Codex 登录就一定能用吗？</summary>

账号还需具备所选审核模型的访问权限。可在面板「审批账号 → 检测」检查本机凭据，支持的登录配置见[验收记录](docs/guardian-0.172.0-validation.md)。

</details>

<details>
<summary>如何更新、切换包型或卸载？</summary>

面板可检查、下载并校验更新包，升级保留设置与历史统计；切换包型请完整解压目标 ZIP 后再安装或连接。

- **Portable**：点击「断开连接」移除 Antigravity 登记并保留本文件夹数据。切换到安装版前，先退出 Antigravity → 点击「断开连接」→ 确认面板退出 → 再打开安装版。
- **Standalone / Lite**：点击「完整卸载」移除插件与开机启动，并永久删除本地日志、统计、设置、缓存和备份。操作前请先完全退出 Antigravity。

</details>

<details>
<summary>支持 Orca 或纯 Antigravity CLI 环境吗？</summary>

支持。安装版与免安装版均默认启用 `%APPDATA%\orca\agy-sessions\*\brain` 动态会话根目录模式，并兼容缺少 `userSettings` 的纯 CLI `config.json`。

如需在 `approval.json` 的 `transcriptRootPatterns`（或免安装版 `data/installation.json`）中为其他宿主添加模式，需满足：已展开环境变量的绝对非 UNC 路径、仅含一个作为完整路径段的 `*`（匹配 `[A-Za-z0-9_-]{1,128}`）、`*` 前至少两级固定目录。对话 ID 归属、固定 transcript 文件名与防重解析点校验均保持不变。可使用 `scripts\Doctor.ps1` 查看生效模式及当前匹配的会话目录数量。

</details>

## 开发与开源

构建需要 Windows x64、PowerShell 7、.NET 10 SDK、Node.js 22+、Rust stable 和 MSVC C++ 构建工具。

```powershell
.\scripts\Update-Local.ps1 -BuildOnly   # 增量构建，不安装到本机
```

[构建与发行验收](docs/packaging-runbook.md) · [变更记录](CHANGELOG.md) · [Apache-2.0](LICENSE) · [第三方声明](NOTICE)

反馈问题请附版本、复现步骤和错误信息，并隐去私人路径、凭据及原始对话。

## 友链

- [LINUX DO — 新的理想型社区](https://linux.do/)
- [仓鼠症大结局 Hamster Archiver](https://github.com/CarlosZ16420/hamster-archiver)
- [流量账本 Data Traffic Ledger](https://github.com/CarlosZ16420/DataTrafficLedger)
