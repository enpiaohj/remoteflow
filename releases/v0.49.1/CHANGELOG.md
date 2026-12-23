## [0.49.1] — 2026-12-23

修复 Mac 高速画面在 Windows 端切窗口或使用组合键失焦后 `⌘ (Command)` 修饰键残留卡死导致单击程序坞图标变成在访达中显示应用的问题，轻代理同步升级至 `0.1.0-r6`。
本版本提供 Windows x64 产物。未含 macOS 产物（本机无 macOS 构建环境）。

### Fixed
- **彻底修复 Mac 高速画面修饰键卡死问题（Windows + Mac 轻代理 `0.1.0-r6` 双端校准）**：
  - Windows 播放器（`player.js`）在窗口失焦（`blur`）、标签页隐藏（`visibilitychange`）或切换 `Ctrl → ⌘` 映射时自动释放所有已按下的修饰键并发送 `mods_reset`，每次鼠标按下/抬起均实时上报当前修饰键掩码。
  - Mac 轻代理（`RemoteFlowAgent` v0.1.0-r6）跟踪活跃修饰键，在每次鼠标点击与按键前结合客户端实时掩码与系统 `CGEventSource` 状态自动释放任何残留修饰键，并显式写入鼠标事件的 `CGEventFlags`（会话断开时自动清零），避免程序坞单击被误判为 `⌘+单击`。

### Upgrade / Rollback
- 升级：正常退出 v0.49.0 后运行本版 EXE，或使用应用内更新；连接 Mac 后点击会话顶部提示条一键升级轻代理至 `0.1.0-r6`（保留现有证书与令牌，不影响其他设备）。
- 回退：正常退出本版后运行保留的 v0.49.0 EXE。

### Verification
- 本地发布门禁 `scripts/release-check.ps1`：构建 0 警告、0 错误；Core 182 项、Integration 1,019 项（5 项外部云服务测试跳过）、Windows 441 项（7 项需本机 WinRM 的测试跳过），全部通过，0 失败。
- 正式 EXE 冒烟与走查（隔离数据）：版本 `0.49.1+fc52cbd`，首帧画出 1246 ms、可交互合计 1286 ms，退出码 0，无 `-wal` / `-shm` 残留，日志无警告与错误；更新压缩包已验证仅含单一 `RemoteFlow-v0.49.1-win-x64.exe`。
- 未执行：macOS 构建（本机无 macOS 环境）。

### Artifacts
- `RemoteFlow-v0.49.1-win-x64.exe`
  - Size：215,930,724 bytes
  - SHA-256：`3FFB360E4FD7FB39F35B2EF8998A4139EC614ACE87177BB76C3A8CAD47D2434F`
- `RemoteFlow-v0.49.1-win-x64.zip`（内含同一份 EXE）
  - Size：94,192,878 bytes
  - SHA-256：`C9A18CF6ECA47ABA8A43556819EB48C8A0E2AA57ECDE6FF53414DAE3EDCF6660`
- `RemoteFlow-v0.49.1-source.zip`（由标签 `v0.49.1` 导出，不含 `releases/`）
  - Size：8,545,176 bytes
  - SHA-256：`5C8C2423652E4CAFF2251ABA257314EDBD06C3C7FE075B6C2DDE90E14616AAAE`
