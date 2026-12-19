# Gravity Guardian v0.6.13

感谢 [@k08255-lxm](https://github.com/k08255-lxm) 提交 [PR #3](https://github.com/CarlosZ16420/gravity-guardian/pull/3)，为无工作区会话、子代理审核和可选委派提供支持。

## 会话与审核

- 没有打开工作区时，联网搜索等操作可以正常送审。依赖工作区的文件操作仍需验证路径。
- 子代理可沿系统委派记录追溯单一用户任务，支持嵌套。父会话出现其他用户消息、时间无法核实或委派关系不明确时，停止继承，避免误用其他任务的授权。
- 「偏好设置」新增 MCP 白名单，以及 MCP、工作区写入、沙盒命令和联网搜索的委派开关。**默认全部关闭**。开启后，符合条件的操作跳过 Guardian 模型审核，交由宿主原生权限规则处理。记录异常时不启用这些委派。
- 直接注册的 MCP 工具按完整名称或显式通配符匹配。有独立服务器字段时可用 `server` 或 `server/tool`。工作区写入委派不包括 `AGENTS.md` 和 `AGENTS.override.md`。
- **沙盒命令委派不限命令内容**，脚本也可以修改文件。已启用的误删保护仍优先执行。详见[委派设置](https://github.com/CarlosZ16420/gravity-guardian/blob/v0.6.13/plugin/README.md)。

## 在线更新

临时网络故障、部分 HTTP 错误或数据接收不完整时，更新器最多尝试三次。检查、下载校验或启动更新失败时，可在数据目录的 `updates/last-update-failure.log` 查看最近一次失败的时间、版本、阶段和原因。此改进从新版更新器生效。

## 下载与升级

Windows x64 用户通常选择 Standalone。已安装 x64 .NET 10 运行时可选 Lite。Portable 自带运行时，配置和数据保存在解压目录。请用 `checksums.sha256` 核对 ZIP，升级前退出正在使用插件的宿主。参见[免安装版说明](https://github.com/CarlosZ16420/gravity-guardian/blob/v0.6.13/docs/portable.md)。
