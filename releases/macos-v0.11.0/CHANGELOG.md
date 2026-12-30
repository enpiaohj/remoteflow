# RemoteFlow macOS v0.11.0

发布日期：2026-12-30 · 上一正式版本 macos-v0.10.0（由 `0.11.0-rc.3` 正式转正，Build 25）

macOS 桌面端全面对齐 Windows 旗舰级工作台与高速连接体验：重构全应用视觉风格、统一顶栏与设置页，完整实装 Windows / Mac 高速画面（WebCodecs + WebGL2 + P2P UDP + XOR FEC）会话视图、内嵌 FreeRDP 连接、本地加密保险库免钥匙串弹窗与云端端到端同步，并同步附带 **Mac 轻代理正式版 `v0.2.2`**。

## 新增
- **Windows / Mac 双端高速画面会话视图（`WinStreamSessionView` / `MacStreamSessionView`）**：
  - 经本地 `http://127.0.0.1` Secure Context 回环桥（`StreamWebViewHost`）零修改复用 `player.js` / `decoder-worker.js` WebCodecs 硬件解码 + WebGL2 零队列渲染。
  - 会话标签清晰区分「⚡ 高速」与常规协议，标题栏内联展示链路状态胶囊（如 `✓ ⚡ P2P UDP 23ms`）、画质/缩放下拉菜单、组合键与紧凑 `⌘K` 快捷搜索。
  - 新增 1:1 对齐 Windows 版的 `SessionQualityPopover` 会话质量悬浮面板（链路、编解码器、真实协商刷新率 `NegotiatedMaxFps`、低帧率「静屏节能」提示、延迟与带宽遥测）。
- **全新统一顶栏（`UnifiedTopBar`）与深度重构设置页（`SettingsPaneView`）**：
  - 全量迁移与重绘 Windows 风格设备图标与身份图标（含全新旗舰蓝屏多色 RDP 图标 `Rdp.svg` / `Rdp.png`）。
  - 全 5 套右键菜单升级为带 SF Symbols、勾选态与危险红项的原生精修菜单；窗口自适应缩放不再出现控件挤压与切换抖动。
- **独立本地加密凭据保险库（`KeychainCredentialVault`）**：
  - 在应用数据目录提供加密本地保险库，彻底消除开发与日常使用中 macOS 系统钥匙串反复弹窗输入密码的问题，并完整支持云端同步解密凭据。
- **随版附带 Mac 轻代理正式版 `v0.2.2`（`RemoteFlow-MacAgent-v0.2.2.command`）**：
  - 修复内外网无损补丁预算倒挂与跨窗口 256×256 幽灵残影，补齐 6 波熔断退避、滑动窗口动效检测与毫秒时间戳日志。

## 修复
- **内嵌 FreeRDP 会话稳定性（`native/rdp/remoteflow_rdp.c` / `RdpSession.cs`）**：修复 RDP 窗口闪退与连接失败问题，打包内嵌全部 arm64 FreeRDP 依赖 dylib 至 `Contents/Frameworks`。
- **修复会话标签栏冻结与双击窗口闪烁**：修复双击连接后会话标题栏无法切换和关闭的问题，并修复页面切换时窗口尺寸跳变。
- **修复 macOS 双进程 P2P Offer 抢答冲突（`P2pCoordinatorService`）**：检测到本机独立轻代理 `RemoteFlowAgent` 已接管 P2P 时自动让出被控端信令流。
- **修复高速画面无损补丁残影（`player.js`）**：解耦离屏缓存写入分界与显示激活分界，彻底消除切窗后旧画面瓦片残影。

## 升级与回退
- 升级：挂载 `RemoteFlow-v0.11.0-macos-arm64.dmg`，将 `RemoteFlow.app` 拖入「应用程序」覆盖旧版即可；若本机或远端 Mac 充当被控端，建议同步运行 `RemoteFlow-MacAgent-v0.2.2.command` 原地升级轻代理至 `v0.2.2`。
- 回退：重新安装保留的 `macos-v0.10.0` DMG 即可（数据与配置均向后兼容）。

## 验证
- `dotnet build RemoteFlow.slnx -c Release`：0 警告、0 错误。
- `dotnet publish src/RemoteFlow.App.Mac -c Release -r osx-arm64`：0 错误；`scripts/bundle-freerdp.sh` 收齐全部依赖且无残留绝对路径；全部 Mach-O 架构校验为 `arm64`。
- 签名校验：`codesign --verify --deep --strict` 通过（`RemoteFlow Local CodeSign` 持久化本地签名）。
- 实机验证：挂载 `RemoteFlow-v0.11.0-macos-arm64.dmg`，在隔离数据目录启动 `RemoteFlow.app` 存活 6 秒无崩溃，干净退出。
- 自动化测试：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1072 通过 / 5 跳过；`RemoteFlow.IntegrationTests.Mac` 10 通过。
- 未执行：Intel `x64` DMG 构建与实机验证（本机为 Apple Silicon arm64，未安装 x64 OpenSSL/FreeRDP 交叉依赖）、`RemoteFlow.IntegrationTests.Windows`。

## 已知问题
- **未含 Developer ID 公证与 `x64` DMG**：本版 DMG 使用本地自签证书（非 Apple Developer ID 公证），其他 Mac 首次打开需右键「打开」或在「系统设置 → 隐私与安全性」放行；本版仅包含 `arm64`（Apple Silicon）DMG，未包含 Intel `x64` DMG。

## 产物
- `RemoteFlow-v0.11.0-macos-arm64.dmg` —— 74.5 MB（78,157,667 bytes）· SHA-256：`09df8bb1d8fda6eb6ac3223953ec77004aee81e609ee6b83caab93c4dd53c4ef`
- `RemoteFlow-MacAgent-v0.2.2.command` —— 571,159 bytes · SHA-256：`d8ce685ba71aacb79f469ea80466a4aaa64c7b9f6507c81678332c9ac25df4c2`
- `RemoteFlow-macos-v0.11.0-source.zip`（由 Tag `macos-v0.11.0` 生成的白名单源码压缩包，上传至 GitHub Release）

## Git
- Tag：`macos-v0.11.0`
