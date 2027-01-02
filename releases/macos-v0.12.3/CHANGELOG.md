# RemoteFlow macOS v0.12.3

发布日期：2027-01-02 · 上一正式版本 `macos-v0.12.2`（Build `40`）

本次发布为 macOS 冷启动专项加速版本：Release 构建启用静态 registrar（`<Registrar>static</Registrar>`，保留 `<LinkMode>None</LinkMode>` 零裁剪风险），并延后首帧后的云同步与更新服务解析，将 **Intel Mac 冷启动耗时由约 10 秒缩短至 ~2.2 秒（提速近 5 倍），Apple Silicon Mac 冷启动进入 1 秒内（~0.98 秒）**。同时提供 **Apple Silicon (`arm64`)** 与 **Intel (`x64`)** 两份自包含 DMG（内嵌 FreeRDP 3.31.1 + OpenSSL 3.6.4，全依赖 `minos 13.0`）以及 **Mac 轻代理正式版 `v0.2.12`**。

## 新增与改进
- **macOS 冷启动大幅提速（5×）**：
  - `RemoteFlow.App.Mac.csproj` Release 切换为 `<Registrar>static</Registrar>`，彻底消除启动期 `xamarin_register_assembly` 动态全量扫描程序集的耗时；保留 `<LinkMode>None</LinkMode>`，避免 IL 裁剪误伤 `System.Text.Json` / DI / `SSH.NET` 等反射路径。
  - `AppDelegate.DidFinishLaunching` 将 `CloudSyncAutoRunner.Start` 与 `UpdateViewModel.StartAutomaticChecks` 的首次 DI 解析延后至主窗口 `MakeKeyAndOrderFront` 之后的下一轮消息循环执行，不阻塞首帧绘制。

## 升级与回退
- **升级**：按本机芯片选择 `RemoteFlow-v0.12.3-macos-arm64.dmg`（Apple Silicon）或 `RemoteFlow-v0.12.3-macos-x64.dmg`（Intel），挂载后将 `RemoteFlow.app` 拖入「应用程序」覆盖旧版即可。首次在 macOS 15+ 打开未公证版本若遇 Gatekeeper 拦截，可在「系统设置 → 隐私与安全性」底部点「仍要打开」或执行 `xattr -cr /Applications/RemoteFlow.app`。
- **回退**：退出新版并重新安装保留的 `macos-v0.12.2` DMG 即可（数据与配置向后兼容）。

## 验证
- **Mac Mini（Apple Silicon `arm64`，macOS 27.3.1）挂载 DMG 实机冒烟**：
  - 挂载 `RemoteFlow-v0.12.3-macos-arm64.dmg`，核验 `CFBundleShortVersionString=0.12.3`、`CFBundleVersion=41`、`codesign --verify --deep --strict` 通过，隔离数据目录冷启动至数据库就绪实测 **0.980 s**，零报错。
- **Intel MacBook Air（`x86_64`，macOS 15.8.5）挂载 DMG 实机冒烟**：
  - 挂载 `RemoteFlow-v0.12.3-macos-x64.dmg`，核验 `CFBundleShortVersionString=0.12.3`、`CFBundleVersion=41`、`codesign --verify --deep --strict` 通过，隔离数据目录冷启动至数据库就绪实测 **2.227 s**（对比 `v0.12.2` 约 10 秒），零报错。
- **架构与依赖校验**：两份 DMG 全部 Mach-O 架构一致、零绝对路径依赖、随包 FreeRDP 3.31.1 与 OpenSSL 3.6.4 均为 `minos 13.0`。
- **自动化测试**：全量回归 `RemoteFlow.Core.Tests` 217/217、`RemoteFlow.IntegrationTests` 1,084 通过（5 跳过）、`RemoteFlow.IntegrationTests.Windows` 474 通过（7 跳过）、`decoder-worker.test.cjs` 6/6。

## 已知问题
- **未含 Developer ID 公证**：本版两个 DMG 均使用 ad-hoc 签名，未经过 Apple 公证；macOS 15 Sequoia 及以上版本首次打开需在「系统设置 → 隐私与安全性」中点击「仍要打开」或执行 `xattr -cr /Applications/RemoteFlow.app`。

## 产物
- `RemoteFlow-v0.12.3-macos-arm64.dmg` —— 62,632,843 bytes · SHA-256：`A5E9D35DFEDDC6E880379E0C94D509BD294E926495865CE04B492EF144CA3459`
- `RemoteFlow-v0.12.3-macos-x64.dmg` —— 64,689,978 bytes · SHA-256：`F7D801B375CB5B65A56BF8AB83FDA50139DA708B77E38001F2153432052CEA7E`
- `RemoteFlow-MacAgent-v0.2.12.command` —— 702,117 bytes · SHA-256：`81840BFA4F05F80F7250E1766187A66F9EBE67D13953A39B7494C7633519D9FA`
- `RemoteFlow-macos-v0.12.3-source.zip` —— 9,793,533 bytes · SHA-256：`2DF212DE9B00C56D7CA3F4A7A6184BF6FB95AE990DBE847AC2A68607BA32BA26`

## Git
- Commit：`3d4d380`（源码基线）
- Tag：`macos-v0.12.3`
