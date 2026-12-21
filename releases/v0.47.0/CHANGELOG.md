## [0.47.0] — 2026-12-21

新增基于开源 Hysteria2（QUIC + BBR/Brutal）的独立「网络代理」模块，采用纯 MIT/BSD 内嵌客户端引擎，免管理员权限开箱即用；同时修复浅色玻璃主题下连接遮罩按钮悬停不可见问题。
本版本提供 Windows x64 产物。未含 macOS 产物（本机无 macOS 构建环境）。

### Added
- **Windows x64 独立「网络代理」模块（Hysteria2 / QUIC + BBR/Brutal）**：
  - 内嵌由 `native/hy2/` 源码构建的纯 MIT/BSD 客户端引擎（`remoteflow-hy2.exe.gz`，压缩后约 3.9 MB，基于 `github.com/apernet/hysteria/core/v2 v2.14.1`），零 GPL / LGPL / 虚拟网卡驱动依赖。
  - 单一本地混合代理端口（默认 `10808`）同时提供 HTTP CONNECT / 明文 HTTP 与 SOCKS5h（远程 DNS）服务，内置旁路直连分流、证书 SHA-256 指纹固定、BBR / 可选 Brutal 带宽提示与可选 Salamander 混淆，并支持自动重连。
  - **SSH 控制面远程运维**：对支持 systemd 的远程 Linux SSH 服务器提供只读环境与 BBR / `UDP 443` 空闲检查、一键部署开源 Hysteria2 常驻服务（`remoteflow-hy2.service`）、独立写入 `/etc/sysctl.d/99-remoteflow-bbr.conf`（`fq`、`bbr`、`tcp_slow_start_after_idle=0`、`tcp_mtu_probing=1` 与 16 MB UDP 缓冲，不改写原 `sysctl.conf`）及一键卸载清理。
  - **安全凭据管理**：自动生成自签 ECDSA P-256 证书并在客户端强制校验精确 SHA-256 指纹；代理密码与混淆密钥经 Windows DPAPI 加密独立存储，不写入 `settings.json` 或日志。
  - **系统与终端代理接管**：通过 WinINet 接管默认 LAN 手动代理并保留原有配置与绕过规则；默认开启「同步命令行代理环境变量」开关（同步用户级 `HTTP_PROXY`、`HTTPS_PROXY`、`ALL_PROXY` 与合并白名单后的 `NO_PROXY`，停止或退出时自动还原，亦可在设置中按需关闭）。
  - **工作台快捷操作与状态反馈**：连接列表右键提供「网络代理」子菜单，支持单一确认对话框部署并改端口、一键启停、连接测试（展示远程节点与 UDP 端口、本地端口、拥塞控制、TLS 指纹、握手延迟与出口 IP）及复制 PowerShell 代理命令；列表行、服务器下拉框与右下角状态栏均以语义图标与关键连接信息实时展示状态。

### Changed
- **设置页重组与微软规范术语**：将「网络代理」标签页置于 `VNC` 之后，优化卡片层级、空节点提示、端口展示与折叠高级选项；全套界面文案统一遵循 Microsoft 简体中文专业术语规范。
- **启动前端到端校验与进程缓存**：本进程内复用已通过 SHA-256 校验的引擎解压目录；启动时先经本地混合端口执行一次纯 IP 端到端握手校验，失败时直接回滚而不接管系统代理；引擎日志仅提取固定中文故障类别，不暴露目标地址、域名或密钥。
- 移除前期实验性的 SSH 动态转发代理及手写 HTTP 代理桥，数据流量不再受 SSH 的 TCP-over-TCP 队头阻塞限制。

### Fixed
- 修复浅色玻璃主题下会话连接遮罩（深色背景）中「取消连接」按钮鼠标悬停时因浅色主题悬停底色与深色文字叠加导致按钮不可见的问题。
- 修复右下角状态栏代理信息因复用仅绑定文本的按钮模板而显示为空的问题。

### Upgrade / Rollback
- 升级：正常退出 v0.46.0 后运行本版 EXE，或使用应用内更新。设置文件新增 `Acceleration` 配置节，旧设置与连接数据照常读取。
- 回退：正常退出本版（确保已停止网络代理并恢复系统代理设置），运行保留的 v0.46.0 EXE；旧版会忽略新增配置节。

### Verification
- 本地发布门禁 `scripts/release-check.ps1`：构建 0 警告、0 错误；Core 182 项、Integration 996 项（5 项外部云服务测试跳过）、Windows 440 项（7 项需本机 WinRM 的测试跳过），全部通过，0 失败。
- Go 引擎单元测试（`native/hy2`）：配置校验、Salamander 混淆往返、SOCKS5h / HTTP CONNECT / 明文 HTTP 代理全通过；`go version -m` 与 `go list -deps` 许可证审计确认 14 个编入模块均为 MIT / BSD-3-Clause / Apache-2.0。
- 正式 EXE 冒烟与走查（隔离数据）：首帧 1372 ms、可交互 1407 ms，退出码 0，无 `-wal` / `-shm` 残留，日志无警告与错误；更新压缩包已验证仅含单一 `RemoteFlow-v0.47.0-win-x64.exe`。
- 实机验证（RC 阶段）：在远程 Linux 服务器部署 Hysteria2 + BBR，使用内置纯 MIT `remoteflow-hy2` 引擎开启系统代理后浏览器出口切换、设置页、状态栏与右键子菜单交互均确认正常。
- 未执行：macOS 构建（本机无 macOS 环境）。

### Artifacts
- `RemoteFlow-v0.47.0-win-x64.exe`
  - Size：214,132,580 bytes
  - SHA-256：`FBFDEF6DE7D48E87CD8ECCA65D45DC5DAEF6BFF42BC1F9C8CCE8A109F0A8A7E8`
- `RemoteFlow-v0.47.0-win-x64.zip`（内含同一份 EXE）
  - Size：93,441,632 bytes
  - SHA-256：`DDB4D30C3D86D2D23EC437104871F27DB132537CFF98C292B8901C00FA432E92`
- `RemoteFlow-v0.47.0-source.zip`（由标签 `v0.47.0` 导出，不含 `releases/`）
  - Size：8,328,511 bytes
  - SHA-256：`D95441003D4BB9723C402A6C68A501CAC3BDEE7274053CE87B6D32E697E931A8`
