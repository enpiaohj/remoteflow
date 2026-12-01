# RemoteFlow v0.35.2

发布日期：2026-12-01

终端配色改进：提高 SSH 各主题的文字对比度，新增 Campbell 配色方案；PowerShell 会话增加使用限制说明。
本版本提供 Windows x64 产物。未含 macOS 产物（终端页面与设置的共享改动未在 Mac 上构建验证）。

### Added
- SSH 终端主题新增「Campbell（Windows 终端）」配色方案，与 PowerShell 会话一致。回退到旧版本时该选项显示为 Dark Gray，其他设置不受影响。
- PowerShell 会话上方显示说明：PowerShell 远程处理（WinRM）不支持需要交互式终端的应用程序（例如 Claude、Codex 和 Vim），请改用 SSH 连接；可选择「不再显示此消息」。帮助页同步说明。

### Changed
- SSH 终端各主题（含跟随应用的深 / 浅色）把对背景对比度低于 4.5:1 的颜色提亮或加深，色相与背景不变。

### Known Issues
- PowerShell 会话上方的说明在「正在连接」期间被状态遮罩盖住，连接成功后可见。
- Solarized Dark 为达到对比度要求提亮了部分颜色，与该配色的原版略有差别；Campbell 沿用微软默认色值，未做对比度调整。
- 沿用：SSH「初始命令」以换行符结尾，Windows 目标上可能只填入不执行（未验证）；服务器同时开放两种认证时错密码记两次失败；关闭 SSH 会话时有读取循环超时警告；个别自动化测试偶发失败、重跑通过；Windows 产物未签名；macOS 端未构建验证。

### Upgrade / Rollback
- 升级：正常退出 v0.35.x 后运行本版 EXE，或使用应用内更新；ZIP 解压后包含同一份 EXE。数据库与凭据保险库格式未改动；设置文件新增两项（Campbell 配色开关、PowerShell 说明是否已关闭）。
- 回退：正常退出本版，运行保留的 v0.35.1 EXE 即可。选用过 Campbell 时，旧版显示为 Dark Gray，其他设置保持不变；旧版启动时会重新保存设置，之后再升级需要重新选择 Campbell。

### Verification
- `dotnet build RemoteFlow.slnx -c Release`：通过，0 警告、0 错误。
- Release 测试：Core 182 项通过；Integration 794 项通过、5 项外部云服务测试跳过；Windows 360 项通过、7 项需本机 WinRM 的测试跳过。合计 1,336 项通过，0 失败。新增 6 套主题的对比度检查，以及 Campbell 设置保存读回、落盘主题名兼容旧版本的测试。
- 正式 EXE（隔离数据，本机测试 SSH 服务器）：默认 Dark Gray 与 Campbell 各走查一次，验证码登录后输出全部 ANSI 颜色并截图核对；关于页版本 `v0.35.2`；退出码 0，无 SQLite WAL / SHM 残留；日志仅有关闭会话时的读取循环超时警告（见 Known Issues）。
- 回退 / 升级（隔离数据，已选 Campbell、字号 16）：v0.35.1 → v0.35.2 → v0.35.1 → v0.35.2，四次均正常启动、退出码 0，无警告与错误日志；字号始终保持 16，回退后其他设置未被重置。
- 设置页主题选择与 PowerShell 说明条（开发构建、隔离数据）：可选中 Campbell 并显示预览；说明条出现、选择「不再显示此消息」后隐藏并保存。说明条外观是临时关闭「正在连接」遮罩后截图核对的。
- 未执行：连接成功的 PowerShell 会话中说明条的实际显示；真实 SSH 服务器上的配色；macOS 构建。

### Artifacts
- `RemoteFlow-v0.35.2-win-x64.exe`
  - Size：75,522,998 bytes
  - SHA-256：`186315366A0599B9E8CD667C480A0267FB808338C125980AB248D2FCDF6764BC`
- `RemoteFlow-v0.35.2-win-x64.zip`（内含同一份 EXE）
  - Size：69,924,582 bytes
  - SHA-256：`BB5D446DC5762A23C9C5D6FE5E2503A0A88228CA087374B343AF73CEA3DDA3EC`
