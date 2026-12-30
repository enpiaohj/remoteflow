# RemoteFlow v0.53.3

发布日期：2026-12-30

面向 **Windows / Mac 双端高速画面传输（含 Windows 内建高速被控服务与 Mac 轻代理 `v0.2.2`）** 的刷新稳定性与无损补丁一致性专项正式版：彻底根治跨窗口切换时 256×256 旧窗口残影贴片钉死在屏幕中央的问题、修复 Mac 轻代理内外网补丁预算倒挂导致的百波截屏风暴、补齐双端 6 波熔断退避与客户端离屏缓存强一致协议，并解决 macOS 双进程抢答 P2P Offer 冲突。同时同步发布 **macOS 桌面端正式版 `macos-v0.11.0`**（独立版本线，含 Apple Silicon `arm64` DMG）。

## Fixed
- **根治高速画面无损补丁层跨窗口“幽灵旧窗口贴片”残影（Mac 轻代理 `v0.2.2` + 双端播放器 `player.js` + Windows 被控端）**：
  - 移除 Mac 轻代理 `RemoteFlowMacP2pHost.swift` 中 4 处 `patch_clear` 的 UDP 不可靠快通道发送，改为严格走有序可靠控制流 FIFO 顺序到达，彻底消除高 `seq` 抢跑丢弃有序流在途瓦片导致服务端 `prevHashes` 与客户端离屏画布永久脱钩的根因。
  - 双端共用播放器 `src/RemoteFlow.App/Assets/MacStream/player.js` 将缓存写入分界（`canvasWipeSeq`，仅 `wipe: true` 推进）与显示激活分界（`supersededPatchSeq`，软隐藏与实时视频帧推进）解耦：被视频帧超越的有序流瓦片仍静默落盘至离屏画布维持与服务端 100% 一致，但绝不翻开补丁层回闪。
  - Mac 轻代理在大面积切窗/关闭弹窗（脏块 `>= 12` 或占比 `>= 35%`）、在途多波或 2.5 秒内刚发补丁被打断、以及连续 6 波 `hasMore` 熔断退避时自动执行 `patch_clear(wipe: true)` + 全量重建；Windows 被控端 `WinStreamHostEngine.cs` 同步加入 6 波熔断清空与重建。
- **修复 Mac 轻代理内外网无损补丁预算倒挂引发的百波补丁风暴（`v0.2.2`）**：
  - 修正 `MacLosslessPatchEncoder` 预算（内网 `480KB` 超清 / `300KB` 均衡，公网 `220KB` 超清 / `150KB` 均衡，单瓦片上限 `128KB`）并按瓦片体积从小到大排序，配合 64KB 字节节流发送与 6 波 `hasMore` 2.5 秒退避熔断，公网 1080p 超清由连续百波卡死缩短至 2–4 波收敛。
  - 新增 250ms / 4 帧（`>= 2.4KB`）滑动窗口动效检测，及时识别局部滚动/终端输出/小窗视频，避免画面长期滞留在旧无损静态层。
- **修复 macOS 独立轻代理与桌面客户端双进程抢答 P2P Offer 冲突**：
  - `P2pCoordinatorService` 在 macOS 检测到独立 `RemoteFlowAgent` 进程运行且 `mac-p2p.json` 已启用时自动让出被控端信令流，避免双进程竞争同一 Offer 引发打洞失败。
- **修复 `SshMacStreamDeployer` 导出 `Info.plist` 硬编码旧版本号的问题**：
  - 同步更新 `CFBundleVersion` / `CFBundleShortVersionString` 至 `0.2.2`，与 `MacStreamProtocol.CurrentAgentBuild` 和脱机安装脚本保持一致。

## Improved
- **Windows 被控端高速流静屏防抖与广域网限幅（`WinStreamHostEngine`）**：
  - 键鼠活跃 2 秒内静屏门槛提高至 `550ms`（纯画面静置保持 `200ms`），减少输入停顿间隙的图层切换呼吸感；根据 `net_fb` 链路类型在公网自动应用 `220KB`（超清）/ `150KB`（均衡）单波预算。
- **Mac 轻代理日志与协商刷新率可观测性（`v0.2.2`）**：
  - `[MacP2p]` 日志统一增加 `[HH:mm:ss.SSS]` 毫秒时间戳，并将启动日志 `deviceCode=` 明确为 `configCode=`；`hello_ack` 与 `stat` 新增上报真实协商刷新率 `maxFps`，`MacStreamSession` 同步解析暴露 `NegotiatedMaxFps`。

## Upgrade / Rollback
- 升级：正常退出旧版后运行本版 `RemoteFlow-v0.53.3-win-x64.exe` 或通过应用内更新升级；Mac 被控端可通过右键「维护 → 更新或重新部署代理…」、菜单栏「检查更新…」或运行 `RemoteFlow-MacAgent-v0.2.2.command` 原地升级至 `v0.2.2`（自动保留系统权限与 P2P 绑定）。
- 回退：正常退出本版后运行保留的 `v0.53.2` EXE；macOS 桌面端对应正式版见独立 Release `macos-v0.11.0`。

## Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；`swiftc -O` 编译 `RemoteFlowAgent` `v0.2.2`（0 错误）。
- Tests：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1072 通过 / 5 跳过；`RemoteFlow.IntegrationTests.Mac` 10 通过；`node --check player.js` 通过。
- Artifacts：`RemoteFlow-v0.53.3-win-x64.exe`（PE32+ GUI x86-64）；`RemoteFlow-v0.53.3-win-x64.zip`（根目录仅含单一 EXE）；`RemoteFlow-MacAgent-v0.2.2.command`（内置 `v0.2.2`）。
- 未执行：`RemoteFlow.IntegrationTests.Windows`、Windows 真机启动冒烟走查（本次构建机为 macOS arm64）。

## Artifacts
- `RemoteFlow-v0.53.3-win-x64.exe` —— 221,226,412 bytes · SHA-256：`D66B44DAA336F5E54A162F0EF73A4F87832EB1C50859D408B41B5AD17B9BF0C7`
- `RemoteFlow-v0.53.3-win-x64.zip` —— 93,243,574 bytes · SHA-256：`C13125AE76B93D1D44BE16679793BB7B18995FD6643EFA9A7E1CD437C1FEC477`
- `RemoteFlow-MacAgent-v0.2.2.command` —— 571,159 bytes · SHA-256：`D8CE685BA71AACB79F469EA80466A4AAA64C7B9F6507C81678332C9AC25DF4C2`
- `RemoteFlow-v0.53.3-source.zip`（由 Tag `v0.53.3` 生成的白名单源码压缩包，上传至 GitHub Release）

## Git
- Tag：`v0.53.3`
