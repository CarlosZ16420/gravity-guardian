# Gravity Guardian v0.6.10

本次更新扩展了模型拒绝后的原生人工确认，提供 Standalone、Lite 和 Portable 三种 Windows x64 分发包。

- 模型拒绝高或中等用户授权的请求时，默认交给 Antigravity 原生人工确认，覆盖全部风险级别。只有在原生提示中确认后才能执行。可通过 `escalateAuthorizedDenials` 关闭此行为。
- 确认提示显示授权级别、风险和审核理由。同一请求重试时复用这些信息，旧版记录仍可读取。

Standalone 自带 .NET 运行时，Lite 使用系统 x64 .NET 10，Portable 自带运行时并将配置和审批数据保存在解压目录。下载后可用 `checksums.sha256` 校验 ZIP。升级前请完全退出 Antigravity。Portable 操作见[免安装版说明](https://github.com/CarlosZ16420/gravity-guardian/blob/v0.6.10/docs/portable.md)。
