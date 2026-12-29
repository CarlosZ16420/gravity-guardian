# Gravity Guardian v0.6.14

本版修复 [#4](https://github.com/CarlosZ16420/gravity-guardian/issues/4) 中的 Windows 更新启动与回滚问题。旧版本仍使用随附的启动器，遇到进度停在 5% 或提示更新进程退出时，请按下文迁移，避免反复重试。

## 主要变化

- 独立进程 `GuardianUpdater.exe` 在更新目录运行，等待 Windows PowerShell 5.1 脚本确认就绪。面板通过正常的窗口销毁流程退出。
- 等待 Antigravity、Orca、agy 和插件进程退出。安装版先在暂存目录准备完整程序，再通过同卷重命名切换。跨盘的插件与数据目录不支持这种更新方式。
- 安装版保留恢复记录，健康检查成功后才提交。若在切换期间中断，更新器可根据记录恢复旧程序及安装信息。免安装版也改用目录重命名，避免回滚时合并目录。

## 从 0.6.12 或 0.6.13 手动升级

1. 退出面板、Antigravity、Orca 和所有 agy 会话。备份插件与数据目录，免安装版备份整个程序目录。若插件根目录下已有 `replaced-plugin`，请先按下方说明处理。
2. 下载相同类型的 ZIP 和 `checksums.sha256`，用 `Get-FileHash` 核对 SHA-256，完整解压到新的目录。保留原 ZIP。
3. 在新解压目录中打开 PowerShell。将下列变量改成实际路径。Standalone 与 Lite 使用默认安装路径时可直接沿用最后两行中的目录。

```powershell
$zip = (Resolve-Path '..\gravity-guardian-0.6.14-windows-x64.zip').Path
$sha = (Get-FileHash -LiteralPath $zip).Hash
$plugin = "$HOME\.gemini\config\plugins\gravity-guardian"
$data = "$HOME\.gemini\gravity-guardian-data"
& .\scripts\Apply-Update.ps1 -PackageZip $zip -ExpectedSha256 $sha -PluginDirectory $plugin -DataDirectory $data
```

Lite 文件名为 `gravity-guardian-0.6.14-lite-windows-x64.zip`。Portable 使用下列命令，`$old` 指向旧免安装目录。

```powershell
$old = (Resolve-Path '..\old-portable').Path
$zip = (Resolve-Path '..\gravity-guardian-0.6.14-portable-windows-x64.zip').Path
& .\app\scripts\Apply-Update.ps1 -PackageZip $zip -ExpectedSha256 (Get-FileHash $zip).Hash -PluginDirectory "$old\app" -DataDirectory "$old\data"
```

完成后从原安装位置打开面板，核对版本、服务和历史记录。排查时查看数据目录下的 `updates\last-update.log`。

## 中断与恢复

若安装版数据目录仍有 `installed-update.json`，退出宿主和面板，从新包根目录运行 `& .\scripts\Apply-Update.ps1 -RecoverInstalled -DataDirectory $data -PluginDirectory $plugin`。免安装版从新包根目录运行 `& .\app\scripts\Apply-Update.ps1 -RecoverPortable -PluginDirectory "$old\app" -DataDirectory "$old\data"`。

旧版已产生嵌套目录时，保留损坏目录、整个数据目录和备份。不要把两个目录直接合并。先在副本里核对 `replaced-plugin` 下的配置、插件版本、运行时、脚本和原包文件，确认旧程序完整后将损坏目录整体移到插件目录之外，再把完整副本放回原路径。若无法确认完整性，请保留现场并提交脱敏日志。
