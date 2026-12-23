## [0.49.0] — 2026-12-23

新增 **Mac 高速画面（纯 Swift 硬件编解码轻代理）**，为 Windows 远程连接 macOS 提供媲美原生体验的低延迟 60 FPS 硬编硬解远程桌面，全面支持内网加密 UDP+FEC 极速通道、SSH 跳转主机穿透、云端 E2EE 多设备零摩擦协作，以及无顶条原生 Fluent 会话工作台。
本版本提供 Windows x64 产物。未含 macOS 产物（本机无 macOS 构建环境）。

### Added
- **纯 Swift 原生 Mac 轻代理（`RemoteFlowAgent` v0.1.0-r5，零第三方依赖）**：
  - 通过 SSH 一键自动编译部署至远程 Mac（`/Applications/RemoteFlowAgent.app` + Aqua 用户级 LaunchAgent，无需 `sudo`），内置专属矢量生态图标与 macOS 顶部状态栏控制菜单（实时流状态、TCC 权限点击直达系统设置、在访达中显示、查看运行日志、重启与停止退出）。
  - 基于 macOS `ScreenCaptureKit` + `VideoToolbox` 强制硬件加速编码（Apple Silicon 优先硬编 HEVC，Intel Mac 强制 QuickSync 硬件 H.264 High Profile + CABAC，自动携带 BT.709 / sRGB 色彩元数据），避免软编降级与画面发糊。
  - Windows 端采用 WebView2 + WebCodecs + WebGL2 硬件解码管线与本机回环二进制 WebSocket 桥，支持标清流畅 / 高清均衡 / 超清原画（原生 2x Retina 1:1 像素对齐）三档实时切换，并内置轻代理版本检测与会话内一键热更新。
- **内网加密 UDP + XOR FEC 极速通道与 SSH 跳转主机兼容**：
  - 局域网直连自动握手升级至 AES-256-GCM 加密 UDP 传输（`1360B × 1024` 分片 + XOR 前向纠错恢复丢包）与高频鼠标移动 UDP 极速控制面（`< 1 ms`，消除 TCP 队头阻塞）；外网或经 SSH 跳转主机连接自动沿用可靠 TLS 1.3 TCP 隧道。
  - 修复双屏/Retina 坐标映射、快速移动右击偏移、双击响应与光标重影问题，新增 `Ctrl → ⌘` 快捷键映射（默认开启、可切换）、常用 Mac 组合键发送（`⌘+Space` / `⌘+Tab` / `⌃+Space` / `⌃+⌘+Q` / `⌘+Q` / `⌥+⌘+Esc`）与阻尼平滑滚轮。
- **多设备零摩擦协作与安全接管**：
  - 新增 `macstream-secret` 端到端加密云同步（Vault E2EE，落地仅存平台 DPAPI），同一云账号下的多台设备同步后直接启用 Mac 高速画面。
  - 新增右键「接入现有轻代理 / 重新接入并同步令牌」无损接入能力；更新或重装轻代理时默认保留已有 TLS 证书与认证令牌，不再踢掉其他已接入电脑；标准 VNC 连接后若后台检测到远端 Mac 已装轻代理，顶部自动弹出「接入并切换高速画面」提示条。
  - 多设备接管优化：新连接须先通过令牌认证才接管会话，旧设备收到 `taken_over` 通知后优雅断开并停止自动重连，彻底消除两台电脑互相踢线；令牌或证书过期时自动经已保存 SSH 静默刷新并原地重连。
- **S2 无白条原生 Fluent 会话 UI/UX**：
  - 移除画布内顶部 36px 白条，将传输延迟徽章（`UDP 1ms` / `TCP`）、画质快捷切换与「更多」操作（`Ctrl→⌘`、Mac 快捷键、剪贴板键入、重启轻代理、切换标准 VNC）原生融入窗口标题栏、F11 全屏浮岛、连接质量详情卡片、底部 24px 状态栏单行遥测及会话标签右键菜单。

### Fixed
- **修复多级上下文菜单与无障碍名称解析异常**：修复 `ConnectionsPage` 右键「Mac 高速画面」二级子菜单冒泡重建导致展开异常的问题，并修复 `AccessibleNames.ResolveName` 遇到空文本抛出 `ArgumentOutOfRangeException` 的问题。
- **修复 Mac 轻代理日志 PKCS12 误报**：部署与更新前先停止旧 LaunchAgent 并重置日志，避免切换窗口期刷出 `Failed to load TLS PKCS12 identity`。

### Upgrade / Rollback
- 升级：正常退出 v0.48.1 后运行本版 EXE，或使用应用内更新。旧连接、凭据与网络代理节点照常保留；对已有 Mac VNC 连接可通过右键「Mac 高速画面 → 通过 SSH 一键部署轻代理…」启用高速画面，已部署过早期 RC 轻代理的 Mac 连接后会通过顶部提示条一键升级至 `0.1.0-r5`（保留证书与令牌，不影响其他设备）。
- 回退：正常退出本版后运行保留的 v0.48.1 EXE；旧版将忽略新增的 `MacStream` 元数据并继续使用标准 VNC 连接。

### Verification
- 本地发布门禁 `scripts/release-check.ps1`：构建 0 警告、0 错误；Core 182 项、Integration 1,019 项（5 项外部云服务测试跳过）、Windows 441 项（7 项需本机 WinRM 的测试跳过），全部通过，0 失败。
- 正式 EXE 冒烟与走查（隔离数据）：版本 `0.49.0+a9b6a75`，首帧画出 1432 ms、可交互合计 1471 ms，退出码 0，无 `-wal` / `-shm` 残留，日志无警告与错误；更新压缩包已验证仅含单一 `RemoteFlow-v0.49.0-win-x64.exe`。
- 实机多机验证（RC 阶段）：Windows（RTX 4060 硬解 WebCodecs + WebGL2）直连及经 SSH 跳转主机连接 macOS 15 Intel MacBook Air（Retina 2880×1800），实测内网加密 UDP+FEC、硬件 H.264 High Profile 清晰度、双机云同步与 SSH 无损接入、跨机安全接管不互踢、S2 无白条标题栏 / F11 浮岛 / 状态栏遥测及二级子菜单均正常。
- 未执行：macOS 构建（本机无 macOS 环境）。

### Artifacts
- `RemoteFlow-v0.49.0-win-x64.exe`
  - Size：215,930,724 bytes
  - SHA-256：`A5D445921E61BD521BF9CA657C9C7D9E171D075A7251C846638B572DA4F93E63`
- `RemoteFlow-v0.49.0-win-x64.zip`（内含同一份 EXE）
  - Size：94,191,540 bytes
  - SHA-256：`0A3C888B28CE37E283BED2616052C7CC716EC245C802A9FB6BF216B7AFF9AF09`
- `RemoteFlow-v0.49.0-source.zip`（由标签 `v0.49.0` 导出，不含 `releases/`）
  - Size：8,543,525 bytes
  - SHA-256：`324A53172DD9BC8F6F2A7BEB0B455E420ABE30BF5E57A223CA3A9C3E62BD192E`
