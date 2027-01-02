## [0.55.3] — 2027-01-02

本次发布为 Windows x64 紧急修复版本，修复 `v0.55.2` 中从 Windows 端「开启 Mac P2P」一键部署 Mac 高速画面轻代理时，因内嵌 `RemoteFlowMacAgent.swift` 缺失闭合大括号导致的 Swift 编译失败问题，并同步内嵌最新 **Mac 轻代理正式版 `v0.2.12`**。macOS 桌面端 DMG 同期单独发布在 `macos-v0.12.3`。

### Fixed

- **修复 Windows 端一键部署 Mac 轻代理 / 开启 Mac P2P 失败**：修复内嵌 `RemoteFlowMacAgent.swift` 中 `startCaptureAndReplyHello` 异常分支缺失闭合大括号 `}` 导致的 `swiftc` 编译错误（`attribute 'private' can only be used in a non-local scope`）。
- **同步内嵌 Mac 轻代理 `v0.2.12`**（`MacStreamProtocol.CurrentAgentBuild = "0.2.12"`）：包含 `RemoteFlowMacP2pHost.swift` P2P 打洞 FD 竞态修复、右键 `handleFastRawControl` 自锁死锁修复、管道死锁与 `FileHandle` 异常安全读写修复，以及 `RemoteFlowMacAgent.swift` `H264Encoder` 失效前回调排空与 UDP 控制回调串行化修复。

### Known Issues

- Windows 可执行文件未签名。
- macOS 桌面端 DMG 沿用独立版本线，请前往 `macos-v0.12.3` 下载。

### 安装、升级与回退

- Windows 首次使用可直接运行 EXE，或解压 ZIP 后运行；升级前建议结束活动远控会话并退出旧版本，启动新版后即可正常一键部署 Mac 轻代理 `v0.2.12`。
- 若需回退，退出新版并启动保留的 v0.55.2 程序即可。

### 验证

- Windows Release 全量构建（`dotnet build RemoteFlow.slnx -c Release`）：0 警告、0 错误。
- 单元测试与集成测试：`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,084 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Windows` 474 通过 / 7 跳过 / 0 失败；`tests/RemoteFlow.IntegrationTests.Mac/decoder-worker.test.cjs` 6 通过 / 0 失败。
- 正式包隔离实机走查（`RemoteFlow-v0.55.3-win-x64.exe`，`REMOTEFLOW_DATA_DIR`）：`FileVersion=0.55.3`、主窗口正常渲染（首帧画出 1,471 ms，可交互合计 1,524 ms）、UIA 验证进入「设置」并确认显示 `版本 0.55.3`、正常退出（`ExitCode=0`）、无 `remoteflow.db-wal/-shm` 残留、运行日志 0 警告 0 错误。
- 内嵌 Mac 轻代理 `v0.2.12` 已在 Mac Mini 上通过 `sh -n` 语法检查与 `swiftc -O` 0 错误 0 警告原生编译。

### Artifacts

| 文件 | 字节 | SHA-256 |
| --- | ---: | --- |
| RemoteFlow-v0.55.3-win-x64.exe | 222493145 | 1279364918B07FFE5957BE305600D1FAE1A0B0C6EB86B2E63FC10D271FCE4DA1 |
| RemoteFlow-v0.55.3-win-x64.zip | 97002762 | 8BF28D8EDA75137E20AB2CB93221E80A8C6405616E3B36918C8BD445B7825255 |
| RemoteFlow-MacAgent-v0.2.12.command | 702117 | 81840BFA4F05F80F7250E1766187A66F9EBE67D13953A39B7494C7633519D9FA |
