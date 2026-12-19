<div align="center">
<img src="src/AgApproval.Panel/assets/icon.svg" alt="Gravity Guardian icon" width="88">

# Gravity Guardian

### Informed approvals. Fewer interruptions.

A Windows tool-approval assistant for Antigravity, powered by built-in Codex Native Guardian.

![Source version](https://img.shields.io/badge/source-0.6.13-0071e3?style=flat-square)
![Windows x64](https://img.shields.io/badge/Windows-x64-172a47?style=flat-square)
![Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-26735d?style=flat-square)

**[Download for Windows](https://github.com/CarlosZ16420/gravity-guardian/releases/latest)** · [中文](README.zh-CN.md) · [Issues](https://github.com/CarlosZ16420/gravity-guardian/issues)

[What's New](#whats-new) · [Quick Start](#quick-start) · [Features](#features) · [FAQ](#faq) · [Development](#development)

</div>

Gravity Guardian reviews Antigravity tool requests against your instructions and project rules, then returns decisions to Antigravity while keeping its native permission controls. **No separate Codex CLI installation is needed.**

> Matches the **0.6.13 source**. Grab prebuilt releases from [Releases](https://github.com/CarlosZ16420/gravity-guardian/releases/latest). The panel UI and linked docs are currently in 中文.

New in [v0.6.13](docs/release-0.6.13.md) — sessions without a workspace, scoped subagent review, opt-in delegation and automatic retries for interrupted updates. Sandboxed command delegation skips model review regardless of command content.

<details>
<summary>Panel screenshots (中文 UI, sample data)</summary>

- [Approval overview](assets/readme/panel-showcase.zh-CN.png)
- [Portable panel](assets/readme/portable-showcase.zh-CN.png)

</details>

## What's New

- **Orca support & per-host takeover.** v0.6.12 adds dynamic session transcript roots (`transcriptRootPatterns`), CLI-only `config.json` support without `userSettings`, a collapsible **Apps & Plugins** section with Orca configuration, and independent Antigravity / Orca takeover toggles that selectively bypass disabled hosts. [v0.6.12 release notes](docs/release-0.6.12.md) (中文).
- **Unattended mode.** v0.6.11 adds an opt-in switch that denies actions requiring human confirmation and tells the agent to continue independent work, preserving the original review reason. [v0.6.11 release notes](docs/release-0.6.11.md) (中文).
- **Live model & effort switching.** New installs default to `Codex Reviewer` (`codex-auto-review` / `low`). Switch between `Codex Reviewer`, `ChatGPT 6.0 Luna`, or custom models and set reasoning effort (`low`, `medium`, `high`, `xhigh`, `max`) in **Preferences**—takes effect on the next review. Upgrades keep saved settings; removing the active custom model restores default.
- **PWS deletion protection (on by default).** A local C# preflight (`<1 ms`, `0` tokens) blocks cross-shell recursive deletes (including `cmd /c rd`, `rmdir`, `del`, `erase /s`), unresolved dynamic paths, and drive or share roots (including direct `*` / `*.*`) before calling any model, with zero false positives on normal commands. Toggle anytime in **Preferences**.
- **Update progress.** Displays live update steps and keeps the final outcome (including failures and rollbacks) visible after restart.
- **Portable path & timeout hardening.** Preserves 中文 paths when reading service status via Windows PowerShell and terminates stalled queries after 30 seconds.
- **Native session management.** `ag-guardian-v5` manages review session reuse and rotation bound to the active model and reasoning effort. See [0.6.9 release notes](docs/release-0.6.9.md) (中文).

[![Before and after PWS deletion protection comparison](assets/readme/destructive-fuse-comparison.en-US.png)](assets/readme/destructive-fuse-comparison.en-US.png)

*Local preflight benchmark: intercepts all 6 high-risk recursive deletion scenarios in `<1 ms` with `0` tokens while passing safe controls untouched.*

## Quick Start

1. Open Antigravity at least once on Windows x64 and sign in to Codex under the same Windows account (must have access to `codex-auto-review`).
2. Download a release ZIP, verify it with `checksums.sha256`, and **extract it fully to a writable folder**.
3. Fully exit Antigravity, launch `GravityGuardian.exe`, click **Connect / Repair Connection** (Portable) or **Install / Repair Plugin** (Standalone / Lite), then reopen Antigravity.

| Edition | ZIP Suffix | Notes |
| --- | --- | --- |
| **Portable** | `-portable-` | Bundles .NET runtime; keeps app, settings, and logs inside the extracted folder. See [Portable guide](docs/portable.md) (中文). |
| **Standalone** | *(none)* | Bundles .NET runtime; installs the plugin and data under your user profile. |
| **Lite** | `-lite-` | Uses an existing x64 .NET 10 runtime (`winget install Microsoft.DotNet.Runtime.10 --architecture x64`). |

> Fully exit Antigravity before connecting, switching editions, or updating.

## Features

| Feature | Details |
| --- | --- |
| **Context-aware reviews** | Evaluates tool requests against your rules and returns decisions and denial reasons to Antigravity. |
| **Authorized denial fallback** | Denials marked with high or medium user authorization fall back to Antigravity's native confirmation prompt by default at any risk level, including critical. |
| **Instant takeover toggle** | Pause or resume Guardian anytime from the tray panel to hand control back to native permission rules. |
| **Usage & cost tracking** | View approvals, token counts, cache hit rate, and estimated cost for today, the past 7 days, or a custom range. |
| **Centralized controls** | Install/repair, verify Codex credentials, manage logs, delegate protected directories, and apply verified updates. |

> Reviews send necessary request context to Codex services. Detailed local logs are off by default; cost figures are configurable estimates.

## FAQ

<details>
<summary>Is signing in to Codex enough?</summary>

Your account also needs access to the selected reviewer model. Click **Check** next to Approval Account in the panel to verify local credentials. See the [validation record](docs/guardian-0.172.0-validation.md) (中文) for supported setups.

</details>

<details>
<summary>How do I update, switch editions, or uninstall?</summary>

Use **Check for Updates** in the panel to download, verify, and apply updates while keeping your settings and approval history.

- **Portable:** **Disconnect** removes Antigravity registration and keeps data in the Portable folder. To switch to an installed edition: exit Antigravity, click **Disconnect**, ensure the panel exits, then open the installed edition.
- **Standalone / Lite:** **Full Uninstall** removes the plugin, startup entry, and all local logs, statistics, settings, caches, and backups. Fully exit Antigravity first.

</details>

<details>
<summary>Are Orca and CLI-only Antigravity setups supported?</summary>

Yes. Both installed and portable editions enable `%APPDATA%\orca\agy-sessions\*\brain` by default via `transcriptRootPatterns`, and tolerate CLI-only `config.json` files without `userSettings`.

To add custom host patterns in `approval.json` (or `data/installation.json` for Portable), each entry must be an expanded absolute non-UNC path with one complete `*` segment (matching `[A-Za-z0-9_-]{1,128}`) and at least two fixed directory segments before `*`. Conversation ID ownership, fixed transcript filenames, and reparse-point checks remain enforced. Run `scripts\Doctor.ps1` to inspect active patterns and matching session directory counts.

</details>

## Development

Requires Windows x64, PowerShell 7, .NET 10 SDK, Node.js 22+, stable Rust, and MSVC C++ build tools.

```powershell
.\scripts\Update-Local.ps1 -BuildOnly   # Incremental build without local installation
```

[Packaging & validation](docs/packaging-runbook.md) (中文) · [Changelog](CHANGELOG.md) (中文) · [Apache-2.0](LICENSE) · [Third-party notices](NOTICE)

When reporting an issue, please include the version, repro steps, and error messages, and remove private paths, credentials, and raw transcripts.

## Links

- [LINUX DO](https://linux.do/)
- [Hamster Archiver](https://github.com/CarlosZ16420/hamster-archiver)
- [Data Traffic Ledger](https://github.com/CarlosZ16420/DataTrafficLedger)
