## [0.50.1] — 2026-12-23

新增全路径「禁止远程桌面连接当前本机」循环守卫（覆盖 SSH 跳转主机、本机反向隧道、P2P 与直连，命中时提示并自动取消，避免循环嵌套或锁定桌面会话），并修复 `SessionManager` 漏注 `IP2pRouteFactory` 导致 P2P 会话未走加密隧道的问题。
本版本提供 Windows x64 产物。未含 macOS 产物（本机无 macOS 构建环境）。

### Fixed
- **防远程桌面连回本机死循环（`SelfConnectionGuard`）**：
  - 针对 RDP / VNC / Mac 高速画面，在输入凭据与新建标签前（`MainViewModel`）及会话创建底层（`SessionManager`）双重拦截：覆盖经 SSH 跳转主机指向本机局域网 IP / 主机名 / DNS 别名、经跳转主机访问本机已安装的反向隧道端口、以本机作为跳转主机连回环、P2P 目标即当前本机、以及直连本机默认桌面端口（RDP 3389 / VNC 5900–5909）；保留 SSH / PowerShell / VMware 控制台与外部手工非默认端口转发（如 `127.0.0.1:13389`）。
- **修复 `SessionManager` 漏注 `IP2pRouteFactory`**：
  - 补齐 `SessionManager` 构造函数对 `IP2pRouteFactory` 与 `ITunnelStore` 的注入并透传给内部 `SessionRouteResolver`，确保从连接工作台「在线 P2P 设备」发起的 RDP / SSH / VNC 会话均正确经由 `P2pSessionRoute` 建立端到端加密隧道。

### Upgrade / Rollback
- 升级：正常退出 v0.50.0 后运行本版 EXE，或使用应用内更新。
- 回退：正常退出本版后运行保留的 v0.50.0 EXE。

### Verification
- `dotnet build RemoteFlow.slnx -c Release`：0 警告、0 错误。
- 自动化测试：Core 182 项、Integration 1,031 项（新增 4 项 `SelfConnectionGuardTests`；5 项外部云服务测试跳过）、Windows 441 项（7 项需本机 WinRM 测试跳过），全部通过，0 失败。
- 正式 EXE 冒烟与走查（隔离数据）：版本 `0.50.1+adaae99`，首帧画出 1284 ms、可交互合计 1320 ms，退出码 0，无 `-wal` / `-shm` 残留，日志 0 警告 0 错误；更新压缩包已验证仅含单一 `RemoteFlow-v0.50.1-win-x64.exe`。
- 未执行：macOS 构建（本机无 macOS 环境）。

### Artifacts
- `RemoteFlow-v0.50.1-win-x64.exe`
  - Size：216,983,947 bytes
  - SHA-256：`C640E53A5373D177981EAD9B63902A7604CDD9420E6FC9733552CF74463BFE7E`
- `RemoteFlow-v0.50.1-win-x64.zip`（内含同一份 EXE）
  - Size：94,638,639 bytes
  - SHA-256：`BCC4331E38D7BE384C58C68774E221FB8C66F816A4AB6F2AD1C70F0EB73CE6A3`
- `RemoteFlow-v0.50.1-source.zip`（由标签 `v0.50.1` 导出，不含 `releases/`）
  - Size：12,601,386 bytes
  - SHA-256：`A499FF8C07AA07AD82F86C02844ED502DDD42C8C07142CADC29632A864AD7949`
