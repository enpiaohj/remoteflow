## [0.55.2] — 2027-01-02

本次发布为 Windows x64 稳定性、编解码传输效率与冷启动专项优化版本。未含 macOS 桌面端 DMG 与 Mac 轻代理 `.command` 产物（macOS 产物需 macOS 构建环境）。

### Changed

- **Windows 冷启动性能大幅优化**：
  - 将常驻 P2P 服务信令租约接管（原主线程 5.5 秒同步阻塞）、`CloudSyncAutoRunner` 启动、SCM 服务状态查询、`NeedsInstallOrUpdate` 大文件版本探测、旧开机启动项升级与命令行代理残留恢复全部移入有序后台管线，严格保持“租约接管完成 → 再启动云同步”的刷新令牌安全顺序，首帧绘制与可交互耗时由约 8.1s–11.5s 降至 ~1.5s。
  - 优化 `ResolvePaths()` 轻量读取自定义数据目录（避免创建临时 `LoggerFactory` 与重复反序列化 `settings.json`），首次应用浅色主题直接复用 `App.xaml` 预合并字典。
  - 设置页构造期不再提前触发后台 SSH 探测与中继密钥读取，改为切入「网络代理 / P2P」选项卡按需加载，并将后台管理员在线人数轮询首次启动延后至冷启动完成之后。
  - 后台常驻服务 `PauseSignalingKeepSessionsAsync` 改为并行等待心跳与 SSE 停止，加速主界面启动接管。
- **跨平台热路径性能与效率优化**：
  - 优化 P2P 加密/FEC/多路复用与 `WinStream` / `MacStream` 编解码与转发链路：`ArrayPool` 复用零拷贝缓冲、消除 `P2pPacketCipher` / `WinStreamWireCodec` / `LosslessPatchEncoder` / `MacStreamLoopbackBridge` 热路径多余分配与装箱、减少 `P2pHolePuncher` 与 `WinStreamHostEngine` 锁竞争与帧拷贝。
  - 优化 WebCodecs + WebGL2 播放器（`decoder-worker.js`、`player.js`）：复用 WebGL2 纹理与光标临时画布、优化离屏队列与 rAF 恢复调度，降低高刷与静屏期间的 GC 与 GPU 上传开销。
  - 优化 macOS 原生 Swift 轻代理（`RemoteFlowMacAgent.swift`、`RemoteFlowMacP2pHost.swift`）内存缓冲复用、并发锁粒度与帧发送热路径（源码已同步入库，待 macOS 环境编译发布轻代理）。

### Fixed

- 修复 `MainViewModel.NavigateTo` 每次切换页面重复订阅 `_settingsPage.PropertyChanged` 导致的事件泄漏。
- 修复 `WinStream` / `MacStream` / `RdpSession` / `TransferItemViewModel` 与 `FileTransferViewModel` 中的多处生命周期、并发竞态、句柄/资源释放与边界异常问题。
- 修复 `MediaFoundationH264Encoder`、`WinStreamConsoleWorker` 与 `WinStreamVirtualDisplayManager` 中的资源清理与分辨率协商边界问题。
- 修复 macOS 端 `ClipboardReader`、`RdpScreenView`、`SessionStatusOverlay` 及 `SettingsPaneView` 标签同步等稳定性问题。

### Known Issues

- Windows 可执行文件未签名。
- 本次未含 macOS 桌面端 DMG 与 Mac 轻代理 `.command` 产物；macOS 侧优化需在 macOS 环境中重新打包发布。

### 安装、升级与回退

- Windows 首次使用可直接运行 EXE，或解压 ZIP 后运行；升级前建议结束活动远控会话并退出旧版本，启动新版即可按需自动更新后台常驻服务。
- 若需回退，退出新版并启动保留的 v0.55.1 程序即可。

### 验证

- Windows Release 全量构建（`dotnet build RemoteFlow.slnx -c Release`）：0 警告、0 错误。
- 单元测试与集成测试：`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,084 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Windows` 474 通过 / 7 跳过 / 0 失败；`tests/RemoteFlow.IntegrationTests.Mac/decoder-worker.test.cjs` 6 通过 / 0 失败。
- 正式包隔离实机走查（`RemoteFlow-v0.55.2-win-x64.exe`，`REMOTEFLOW_DATA_DIR`）：`FileVersion=0.55.2`、主窗口正常渲染（首帧画出 1,497 ms，可交互合计 1,542 ms）、UIA 验证成功进入「设置」并在「关于」页显示 `v0.55.2`、正常退出（`ExitCode=0`）、无 `remoteflow.db-wal/-shm` 残留、运行日志 0 警告 0 错误；ZIP 压缩包仅含 `RemoteFlow-v0.55.2-win-x64.exe`。

### Artifacts

| 文件 | 字节 | SHA-256 |
| --- | ---: | --- |
| RemoteFlow-v0.55.2-win-x64.exe | 222489049 | 3F8A035C74943B371529ECA3827E0558F4BE5056A44F9268657837527047C476 |
| RemoteFlow-v0.55.2-win-x64.zip | 97003918 | A1CE9E6BFAB64167ECFE8FB68412B56D9A1693D5C1A5B5F5B935625C72E7EE90 |
