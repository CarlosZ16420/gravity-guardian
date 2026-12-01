# Gravity Guardian v0.6.9

本次发布包含 0.6.8 正式版之后的审核设置、原生会话管理、PWS 误删保护、更新进度与 Portable 兼容修复，提供 Standalone、Lite 和 Portable 三种 Windows x64 分发包。

- **审核模型与思考强度即时设置**：新配置默认使用 Codex Reviewer（`codex-auto-review / low`）；在面板「偏好设置」中选择 Codex Reviewer、ChatGPT 6.0 Luna 或自定义模型，并调整 `low`、`medium`、`high`、`xhigh`、`max`，下一次审核生效。升级保留已有设置，删除当前自定义模型后回到默认选择。
- **原生审核会话管理**：使用 `ag-guardian-v5` 协议管理审核作用域、会话复用与轮换，保持请求、模型及思考强度绑定，沿用完整 Codex Native Guardian 内核与 V8。插件运行无需额外安装 Codex CLI。
- **PWS 误删保护**：默认在模型审核前拦截识别出的跨 Shell 递归删除、动态路径递归删除及盘符 / UNC 共享根递归删除。跨 Shell 识别包含 `cmd /c rd`、`rmdir`、`del`、`erase` 的 `/s` 及紧贴开关写法；盘根 / 共享根直属 `*`、`*.*` 同样拦截。普通不带 `/s` 的 CMD 删除、明确子目录和 `-WhatIf` 等对照继续原审核流程。面板「偏好设置 → PWS误删保护」可即时开关，本地拦截不调用模型、不消耗 Token。
- **更新进度展示**：面板展示等待、校验、解压、替换、启动等步骤；重启后保留成功、失败或回滚结果。
- **Portable 中文路径与查询超时**：Windows PowerShell 读取服务状态时明确使用 UTF-8，保留连接 / 迁移路径中的中文；状态子进程超过 30 秒会被终止并返回明确错误，避免切换流程卡死。
- **三包一致发行**：插件、审批服务、Win32 面板与 Native Guardian Host 统一为 0.6.9。Standalone 自带 .NET 运行时并安装到用户目录，Lite 使用系统 x64 .NET 10，Portable 自带运行时并将程序、配置和审批数据保存在解压目录。发行附件包含三个 ZIP、`release-manifest.json`、`checksums.sha256` 和 `release-build-info.json`。

更新保留已有配置、审批历史和 Codex 登录。连接、切换包型或更新前完全退出 Antigravity。下载后按同一 Release 的 `checksums.sha256` 校验 ZIP；Portable 使用方式见[免安装版说明](portable.md)。
