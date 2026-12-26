# RemoteFlow v0.51.1

发布日期：2026-12-26。

适配 **AppsCloud `v0.19.0`** 实时信令与多应用能力底座：新增同账号托管设备上下线 **SSE 毫秒级实时推送**与**刷新令牌幂等重试**，显著提升托管设备状态实时性与弱网/多进程交接稳定性。
本版本提供 Windows x64 产物。未含 macOS 产物（本机无 macOS 构建环境）。

## Added
- **P2P 托管设备上下线 SSE 实时推送（`event: peer_changed`）**：
  - `AppsCloudP2pSignalingClient` 与 `P2pCoordinatorService` 接入 AppsCloud `v0.19.0` 的 `event: peer_changed`（`online` / `updated` / `offline`）实时事件流，同账号托管设备上下线时立即驱动工作台刷新与浮层提醒，无需等待定时轮询周期；同时透传协调服返回的 `ClientDeviceId`。
  - 新增 `IP2pSignalingClient.StreamEventsAsync` 默认接口方法，对未升级的旧协调服与既有实现保持 100% 向后兼容。
- **刷新令牌幂等容错重试（`X-Idempotency-Key`）**：
  - `AppsCloudClient` 在每次 `POST api/v1/auth/refresh` 自动生成并携带 `X-Idempotency-Key`；若遇弱网超时/连接瞬断，自动间隔 300 ms 以同一 Key 重试一次，精准命中服务端 30 秒幂等宽限窗，避免服务端已轮换但回包丢失导致的误踢掉线。

## Upgrade / Rollback
- 升级：正常退出旧版后运行本版 EXE，或使用应用内更新。建议同步将 AppsCloud 协调服升级至 `v0.19.0` 以启用 `peer_changed` 实时推送与刷新幂等宽限窗（未升级协调服时客户端自动平滑兼容）。
- 回退：正常退出本版后运行保留的 `v0.51.0` EXE。

## Verification
- `dotnet build RemoteFlow.slnx -c Release`：0 警告、0 错误。
- 自动化测试：Core 182 项、Integration 1,062 项（5 项外部云服务测试跳过）、Windows 463 项（7 项需本机 WinRM 测试跳过），全部通过，0 失败。
- 正式 EXE 冒烟与走查（隔离数据目录）：版本 `0.51.1+c62af77`，首帧画出 1564 ms、可交互合计 1612 ms，退出码 0，无 `-wal` / `-shm` 残留，日志 0 警告 0 错误；更新压缩包已验证仅含单一 `RemoteFlow-v0.51.1-win-x64.exe`。
- 未执行：macOS 构建（本机无 macOS 环境）。

## Artifacts
- `RemoteFlow-v0.51.1-win-x64.exe`
  - Size：220,359,129 bytes
  - SHA-256：`42930BBE859C5016563572EC7941E2F936C89CA0F51B510C0D56828C0F908EFA`
- `RemoteFlow-v0.51.1-win-x64.zip`（内含同一份 EXE）
  - Size：96,197,606 bytes
  - SHA-256：`3C7F30EF0DD37743ADBB391217C3A00FA09278944D88FE5431EEC4A8BC38944F`
- `RemoteFlow-v0.51.1-source.zip`（白名单源码快照）
  - Size：9,267,777 bytes
  - SHA-256：`952E4F4AB589C0CF01C8A88C7686EA5FD01C617A3F1B4D030C2903E52823443A`
