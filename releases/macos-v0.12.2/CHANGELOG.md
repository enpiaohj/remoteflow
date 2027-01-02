# RemoteFlow macOS v0.12.2

发布日期：2027-01-02 · 上一正式版本 `macos-v0.12.1`（Build `39`）

本次发布为 macOS 桌面客户端与 Mac 轻代理专项稳定性、性能与体验优化版本，同时提供 **Apple Silicon (`arm64`)** 与 **Intel (`x64`)** 两份自包含 DMG 安装包（内嵌 FreeRDP 3.31.1 与 OpenSSL 3.6.4，全依赖 `minos 13.0`），并随版附带 **Mac 轻代理正式版 `v0.2.12`**。

## 新增与改进
- **AppKit 启动性能、退出收尾与列表渲染优化**：
  - `AppDelegate` 移除启动期主线程同步阻塞的默认分组初始化，退出阶段对会话关闭与服务释放加 5 秒超时保护并执行 `SqliteConnection.ClearAllPools()`，避免异常会话阻塞退出。
  - `MainWindowController` 消除启动与导航切页时的重复 `RefreshAsync()` 查库，按需延迟初始化 `HomePageViewModel` / `VmwarePageViewModel`，FastStream 记忆参数改读 DI 单例 `AppSettings`。
  - `ConnectionListPane` 连接右键菜单改为读取内存缓存凭据（消除主线程同步查库卡顿），并对 `PropertyChanged` 统一主线程封送；`CredentialListSource`、`FlatListSource`、`GroupNavSource`、`SmartViewSource`、`TableSource` 全面补齐 `MakeView` 行/列复用与 `ReloadData` 合批；`DetailView` 缓存凭据页并修复首页行 Auto Layout 约束冲突。
  - `Palette`、`Binder`、`AppKitUiTimer`、`AppKitThemeService` 优化深浅色零分配判断、系统外观切换实时联动与文本绑定防光标跳动。
- **内嵌 RDP / VNC / SSH / SFTP 与高速画面会话优化**：
  - `LayerFramePump` 以 `CATransaction.DisableActions = true` 提交帧内容消除隐式淡入叠影，重建缓冲前先清空旧 `Contents` 并延迟释放防止 UAF，切走或最小化时停止取帧定时器。
  - `RdpScreenView` / `VncScreenView` 与键码映射器补齐 ANSI 物理扫描码及 CapsLock 支持，追踪已按下键并在失焦或离窗时统一释放防卡键，通过 `NSWindow.DidChangeBackingPropertiesNotification` 同步 Retina 缩放。
  - `SshTerminalView` 解除 `WKUserContentController` 循环引用、改用 `JsonDocument` 解析消息并按需合批输出；`FileTransferPaneView` 拆分属性更新逻辑，避免进度刷新重刷目录表与覆盖路径输入。
  - `StreamWebViewHost` 消除 `PostRawJson` 双重 JSON 编解码与拖拽 60Hz 重复系统调用；`ClipboardReader` 与 `StreamClipboardSyncTracker` 结构化区分读取失败/超限，防止异常剪贴板反复拉起辅助进程。
- **随版附带 Mac 轻代理正式版 `v0.2.12`（`RemoteFlow-MacAgent-v0.2.12.command`）**：
  - 修复 `RemoteFlowMacAgent.swift` 中 `startCaptureAndReplyHello` 末尾异常分支缺失闭合大括号导致的编译问题。
  - 修复 `RemoteFlowMacP2pHost.swift` 中 P2P 打洞并发线程关闭 FD 竞态、`handleFastRawControl` 右键自锁死锁、`netstat`/驱动安装子进程管道死锁、`FileHandle` 异常安全读写与 `MacVirtualMicSink` 音频回调非阻塞加锁；`RemoteFlowMacAgent.swift` 修复 `H264Encoder` 失效前排空回调、UDP 控制回调串行化与私有临时目录 `0700` 权限。

## 修复
- **弹窗防冻结**：为 `AppKitDialogService`、`ConnectionEditorSheet`、`CredentialEditorSheet`、`TagManagerSheet`、`ConnectionTestWindow` 全部可关闭模态面板监听 `NSWindow.WillCloseNotification` 触发 `StopModal()`，彻底修复点击标题栏红叉 `×` 导致模态循环永久卡死的问题，并补全弹窗 VM 事件解绑。
- **内嵌 RDP C 封装与桥接安全**（`native/rdp/remoteflow_rdp.c`、`RdpSession.cs`、`RdpFrameBuffer.cs`）：移除多线程不安全的 `unsetenv()`，增加 `send_mu`/`life_mu` 锁保护键鼠发送与通道生命周期，不再在 DVC 线程直接发布局变更，并补齐光标与帧缓冲尺寸防溢出校验。
- **macOS 基础设施层加固**（`MacAccelerationEngine`、`MacAccelerationSystemProxy`、`KeychainCredentialVault`、`MacTunnelHost`）：修复未读 `stdout` 管道写满死锁、系统代理修改并发竞争、凭据保险库 Copy-on-Write 与损坏备份、`0600` 敏感文件权限及 O(1) 尾部日志读取。
- **设置页去抖**：合并 `SettingsPaneView` 多处 `CollectionChanged` 批量重建并消除重复 `Changed` 文本绑定。

## 升级与回退
- **升级**：按本机芯片选择 `RemoteFlow-v0.12.2-macos-arm64.dmg`（Apple Silicon）或 `RemoteFlow-v0.12.2-macos-x64.dmg`（Intel），挂载后将 `RemoteFlow.app` 拖入「应用程序」覆盖旧版即可。若本机或远端 Mac 充当被控端，可按需运行 `RemoteFlow-MacAgent-v0.2.12.command` 原地升级轻代理。
- **回退**：退出新版并重新安装保留的 `macos-v0.12.1` DMG 即可（数据与配置向后兼容）；轻代理如需回退，重新运行 `RemoteFlow-MacAgent-v0.2.11.command` 即可。

## 验证
- **源码与架构签名校验**：
  - `RemoteFlow-v0.12.2-macos-arm64.dmg`：主程序与全部随包 Mach-O 架构校验为 `arm64`，随包 5 个 `Contents/Frameworks/*.dylib`（FreeRDP 3.31.1 + OpenSSL 3.6.4）全部校验 `minos 13.0`、零绝对路径依赖、`codesign --verify --deep --strict` 通过（ad-hoc 签名）。
  - `RemoteFlow-v0.12.2-macos-x64.dmg`：主程序与全部随包 Mach-O 架构校验为 `x86_64`，零绝对路径依赖、`codesign --verify --deep --strict` 通过（ad-hoc 签名）；因本机为 Apple Silicon，未在 Intel 真机实机走查 `x64` DMG。
  - `RemoteFlow-MacAgent-v0.2.12.command`：`sh -n` 脚本语法校验通过，且在 Mac Mini 上以 `swiftc -O` 完成原生 Release 编译（0 错误 0 警告）。
- **Mac Mini（Apple Silicon `arm64`，macOS 27.3.1）挂载 DMG 实机冒烟测试**：
  - 挂载 `RemoteFlow-v0.12.2-macos-arm64.dmg`，核验 `CFBundleShortVersionString=0.12.2`、`CFBundleVersion=40`，在隔离数据目录启动 `RemoteFlow.app`，运行稳定、SQLite 数据库 Schema 自动迁移至 v8、应用日志 0 警告 0 错误，收到退出信号后干净退出。
- **自动化测试**：
  - macOS `arm64`：`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests.Mac` 编译通过（非写入用例 3 通过；7 个钥匙串写入用例因无头 SSH 会话登录钥匙串默认锁定未在桌面会话重跑）。
  - Windows 全量回归：`dotnet build RemoteFlow.slnx -c Release` 0 警告 0 错误；`RemoteFlow.Protocol.Rdp.Mac` 0 警告 0 错误；`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,084 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Windows` 474 通过 / 7 跳过 / 0 失败；`tests/RemoteFlow.IntegrationTests.Mac/decoder-worker.test.cjs` 6 通过 / 0 失败。

## 已知问题
- **未含 Developer ID 公证**：本版两个 DMG 均使用 ad-hoc 签名，未经过 Apple 公证；首次打开时若遇系统安全提示，请右键选择「打开」或在「系统设置 → 隐私与安全性」中放行。
- `x64` DMG 为在 Apple Silicon 机器上交叉构建并通过 Mach-O 架构与签名严格校验，本次未在 Intel Mac 真机执行交互冒烟。

## 产物
- `RemoteFlow-v0.12.2-macos-arm64.dmg` —— 61,729,883 bytes · SHA-256：`8B70F569953FCD09681E83BAC3B8D22A7D841858EDCF2DD1B49FB9E983727930`
- `RemoteFlow-v0.12.2-macos-x64.dmg` —— 63,597,179 bytes · SHA-256：`9FCCE4B0823004FA53271FD5F41842CC1EEB63F8DBD82D521ABD62F80D65E1E3`
- `RemoteFlow-MacAgent-v0.2.12.command` —— 702,117 bytes · SHA-256：`81840BFA4F05F80F7250E1766187A66F9EBE67D13953A39B7494C7633519D9FA`
- `RemoteFlow-macos-v0.12.2-source.zip` —— 9,793,380 bytes · SHA-256：`76568F8320007F19968A84A0B56A499B327D2CB870BEDA9B7E1B336B7A94BD42`

## Git
- Commit：`3583cba`（源码基线）
- Tag：`macos-v0.12.2`
