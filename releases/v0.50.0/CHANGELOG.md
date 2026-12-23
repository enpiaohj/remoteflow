## [0.50.0] — 2026-12-23

新增 **P2P 点对点直连（无公网 IP、无 SSH 跳转主机）**，支持 Windows 与 macOS 双端免驱动、免管理员权限跨公网直连 RDP / SSH / VNC / Mac 高速画面，并支持用户自有中继（BYO Relay）SSH 一键部署与端到端加密云同步。
本版本提供 Windows x64 产物。未含 macOS 产物（本机无 macOS 构建环境）。

### Added
- **用户态 P2P NAT 穿透与加密流复用引擎（`RemoteFlow.P2p`，零新增第三方依赖）**：
  - 实现纯托管 RFC 5389 STUN 客户端与双服 NAT 分类器（Open / Cone / Symmetric 及端口步长探测），复用同一双栈 UDP 套接字并行采集 LAN IPv4、公网 IPv6 与 STUN 外网映射候选地址。
  - 实现 AES-256-GCM 双向加密 UDP 打洞引擎（64 包滑动防重放窗口、单边对称 NAT 生日端口碰撞探测与最优路径竞速：LAN > IPv6 > 公网 UDP 打洞 > 用户自有中继）。
  - 实现用户态可靠流复用器 `P2pReliableMux`（1180 B MTU 安全分片、滑动窗口 + 累积确认 + SACK、带重传握手的可靠 `StreamOpen`、15 秒 NAT 保活、60 秒对端失联自动回收及主动 `SessionClose` 秒级释放）与通用路由适配器 `P2pSessionRoute : ISessionRoute`，透明承载 RDP、SSH、VNC 与 Mac 高速画面。
- **零知识端到端加密纯信令协调（`appscloud.cn` 仅作信令，绝不中继流量）**：
  - 对接 `AppsCloud v0.18.1` 的 4 个纯内存信令端点（`presence` / `peers` / `signals` / `signals/stream` SSE），Offer/Answer 经主账号 Vault Master Key + 规范化 AAD 端到端加密，仅限同账号未撤销且已解锁保险库的设备互连。
  - 被控端启动恢复云会话后自动上线（支持开机驻留托盘无人值守），严格执行本地 `127.0.0.1` 服务白名单与单会话最小权限隔离（防 SSRF），并内置 Offer `±90s` 防重放、32 字节会话密钥校验与并发会话上限保护。
- **用户自有中继（BYO Relay）一键部署与 E2EE 云同步**：
  - 支持在「设置 → P2P 直连」手动填写或从已有 Linux SSH 连接一键部署/卸载极简 Python3 加密 UDP 盲转发中继（`remoteflow-p2p-relay.service`，`RFR1 + HMAC-SHA256` 鉴权防蹭流量，内置单实例会话与包长上限）；中继仅在双对称 NAT 等极端网络直连失败时自动回落，配置与共享密钥走 `p2p-relay` E2EE 云同步自动分发至同账号全部设备。
- **「设置 → P2P 直连」与工作台「在线 P2P 设备」入口**：
  - 设置页提供被控主机开关与服务白名单、本机 NAT 与 IPv6 一键诊断、自定义 STUN 与自有中继管理；连接工作台顶部新增「在线 P2P 设备」快捷直连与一键保存为连接条。

### Upgrade / Rollback
- 升级：正常退出 v0.49.1 后运行本版 EXE，或使用应用内更新；开启 P2P 直连需在「设置 → 云同步」登录并解锁 `appscloud.cn` 账号。
- 回退：正常退出本版后运行保留的 v0.49.1 EXE。

### Verification
- `dotnet build RemoteFlow.slnx -c Release`：0 警告、0 错误。
- 自动化测试：Core 182 项、Integration 1,027 项（含 8 项 P2P 全栈与双栈 STUN / 回收回归测试；5 项外部云服务测试跳过）、Windows 441 项（7 项需本机 WinRM 测试跳过），全部通过，0 失败。
- 实机跨网实测：手机热点 4G/5G NAT ↔ 局域网 NAT 首次穿透直连成功；配合已上线生产的 `AppsCloud v0.18.1` 验证在线发现、NAT 探测与端到端加密直连。
- 正式 EXE 冒烟与走查（隔离数据）：版本 `0.50.0+a598f50`，首帧画出 1345 ms、可交互合计 1384 ms，退出码 0，无 `-wal` / `-shm` 残留，日志 0 警告 0 错误；更新压缩包已验证仅含单一 `RemoteFlow-v0.50.0-win-x64.exe`。
- 未执行：macOS 构建（本机无 macOS 环境）。

### Artifacts
- `RemoteFlow-v0.50.0-win-x64.exe`
  - Size：216,934,795 bytes
  - SHA-256：`9837AE2426635A10790F0C0342C750E2B967A0A62069DC7D3B00EFB255D71FF2`
- `RemoteFlow-v0.50.0-win-x64.zip`（内含同一份 EXE）
  - Size：94,608,420 bytes
  - SHA-256：`D54D6721BA5899B657D816B57B99A4EA4242068F4D1F38027C42A9A2F4937C0D`
- `RemoteFlow-v0.50.0-source.zip`（由标签 `v0.50.0` 导出，不含 `releases/`）
  - Size：12,593,261 bytes
  - SHA-256：`4FB82F5A8DF69019D38EF897CD88BE4034F819334743E8A7E7785CFBEE58FE2E`
