# RemoteFlow macOS v0.11.1

发布日期：2026-12-30 · 上一正式版本 macos-v0.11.0（由 `0.11.1-rc.10` 正式转正，Build 33）

macOS 桌面端（Apple Silicon `arm64`）补齐双端高速画面双向剪贴板文件/图片同步、Finder 原生文件拖拽发送与实时进度 Toast 浮层，默认启用「匹配本地显示分辨率」并与「原始像素 1:1」自动联动，同时将 P2P 可靠流滑动窗口提升至 192（大文件吞吐提速约 4 倍）、全链路屏蔽第三方远控剪贴板占位文件，并同步附带 **Mac 轻代理正式版 `v0.2.3`**。

## 新增
- **macOS 客户端完整双向剪贴板文件 / 图片同步与原生拖拽传文件**：
  - 新增 `StreamClipboardSyncTracker`：按「文件 URL → 文本 → 图片」优先级 250ms 轮询同步（解决 Finder `Cmd+C` 复制文件附带文件名纯文本被误判的问题），内置跨高速会话防反射与失败摘要撤销重试。
  - `WinStreamSessionView` 与 `MacStreamSessionView` 全面接入 `ClipboardFilesReceived`、`ClipboardImageReceived`、`FileTransferNoticeReceived`、前端 `syncClipboardNow` 立即同步与底部轻量 Toast 进度提示（≥2 MB 文件每推进 10% 实时展示百分比与字节数）。
  - `StreamWebViewHost` 为 `WKWebView` 新增原生 `NSView` 拖放文件支持，拖入 Finder 文件即可直接发送至远端桌面。
- **默认开启「匹配本地显示分辨率」并与「原始像素 1:1」自动联动**：
  - 双端视口严格向下取偶并消除 1:1 模式亚像素滚动条，菜单与提示文案全面统一微软规范术语。
- **随版附带 Mac 轻代理正式版 `v0.2.3`（`RemoteFlow-MacAgent-v0.2.3.command`）**：
  - 修复 `CGVirtualDisplay` Obj-C/Swift ARC 引用计数泄漏与单模式精确激活，支持无限次热切换及断连干净卸载。

## 修复
- **修复 200 MB+ 大文件跨平台剪贴板复制断连与损坏**：
  - `MacP2pMuxStream.send` 新增外层串行锁 `sendLock` 与 `NSCondition` 严格阻塞式滑动窗口，双端 P2P 滑动窗口同步提升至 `192`（乱序窗口 `512`、单 tick 重传上限 `32`），分块调为 64 KB 并套用 `autoreleasepool`；`WinStreamSession` / `MacStreamSession` 改用无短超时原子行写入并补齐接收端 `ExpectedSize` 完整性校验。
- **全链路屏蔽第三方远控剪贴板占位文件**：
  - 过滤网易 UU 远程（`.uuremote_aeaww*`）及 ToDesk / 向日葵 / RustDesk / Parsec 等剪贴板占位文件，防止中途取消在途大文件或覆盖真实剪贴板；同时允许后台标签页接收完成的大文件正常落地至本机剪贴板。
- **修复公网超清无损补丁死循环与远端光标形状同步**：
  - 消除 Mac 轻代理公网超清预算下未收敛续传块触发无限 `wipe` 的问题，统一桌面模式双端远端指针形状显示。

## 升级与回退
- **升级**：挂载 `RemoteFlow-v0.11.1-macos-arm64.dmg`，将 `RemoteFlow.app` 拖入「应用程序」覆盖旧版即可；若本机或远端 Mac 充当被控端，建议同步运行 `RemoteFlow-MacAgent-v0.2.3.command` 原地升级轻代理至 `v0.2.3`。
- **回退**：重新安装保留的 `macos-v0.11.0` DMG 即可（数据与配置均向后兼容）。

## 验证
- `dotnet build RemoteFlow.slnx -c Release`：0 警告、0 错误。
- `dotnet publish src/RemoteFlow.App.Mac -c Release -r osx-arm64`：0 错误；`scripts/bundle-freerdp.sh` 收齐 32 个 FreeRDP 依赖 dylib；全部 Mach-O 架构校验为 `arm64`。
- 签名校验：`codesign --verify --deep --strict` 通过（`RemoteFlow Local CodeSign` 持久化本地签名）。
- 实机验证：挂载 `RemoteFlow-v0.11.1-macos-arm64.dmg`，在隔离数据目录启动 `RemoteFlow.app` 存活 6 秒无崩溃，干净退出；本机 `/Applications/RemoteFlowAgent.app` 通过 `RemoteFlow-MacAgent-v0.2.3.command` 原地升级至 `v0.2.3` 并正常运行。
- 自动化测试：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1,074 通过 / 5 跳过；`RemoteFlow.IntegrationTests.Mac` 10 通过。
- 未执行：Intel `x64` DMG 构建与实机验证（本机为 Apple Silicon arm64，未安装 x64 OpenSSL/FreeRDP 交叉依赖）、`RemoteFlow.IntegrationTests.Windows`。

## 已知问题
- **未含 Developer ID 公证与 `x64` DMG**：本版 DMG 使用本地自签证书（非 Apple Developer ID 公证），其他 Mac 首次打开需右键「打开」或在「系统设置 → 隐私与安全性」放行；本版仅包含 `arm64`（Apple Silicon）DMG，未包含 Intel `x64` DMG。
- 剪贴板文件同步当前支持单批次最多 50 个常规文件、总计 ≤2 GB，暂不支持直接复制整个文件夹。

## 产物
- `RemoteFlow-v0.11.1-macos-arm64.dmg` —— 74.4 MB（78,006,566 bytes）· SHA-256：`6f5e241d79a7ece5f7e11b7e3c6db75c65f3dfc3d7171c90221a6013ea5f29f9`
- `RemoteFlow-MacAgent-v0.2.3.command` —— 616,272 bytes · SHA-256：`ba2cebcf0320e1f343b2f3aba068dd2ba57270e7344630e5c5269f4171c32a80`
- `RemoteFlow-macos-v0.11.1-source.zip`（由 Tag `macos-v0.11.1` 生成的白名单源码压缩包，上传至 GitHub Release）

## Git
- Tag：`macos-v0.11.1`
