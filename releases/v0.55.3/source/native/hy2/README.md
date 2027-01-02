# Windows amd64 内嵌的 Hysteria2 系统代理引擎（`remoteflow-hy2`）

`RemoteFlow.Infrastructure.Windows.dll` 的嵌入资源 `RemoteFlow.Acceleration.remoteflow-hy2.exe.gz` 是由本目录源码直接构建的极简 Windows x64 Hysteria2 客户端进程，仅用于本地系统代理模式（单端口混合 HTTP CONNECT / HTTP 与 SOCKS5h + 旁路分流），**不包含**任何 TUN 驱动或 GPL/LGPL 依赖。

## 校验信息

| 项目 | 值 |
| --- | --- |
| 引擎版本 | `hy2-core 2.14.1`（`github.com/apernet/hysteria/core/v2 v2.14.1`） |
| 构建工具链 | `go1.27.5` (`windows/amd64`, `CGO_ENABLED=0`, `-trimpath -buildvcs=false -ldflags="-s -w"`) |
| `remoteflow-hy2.exe` 大小 | `10,147,328` 字节 |
| `remoteflow-hy2.exe` SHA-256 | `1BD42CFA2ACF83BA36E1D22739D0F880DA7B8ED23DE34B52A541DDE8799C0435` |
| `win-x64/remoteflow-hy2.exe.gz` 大小 | `4,085,869` 字节 |
| `win-x64/remoteflow-hy2.exe.gz` SHA-256 | `D36C7CB83934D8D88C3E96DFBE25CBBB0056053085AF1CD7B1F96358B171B2A3` |

## 复现构建

在安装了 Go 工具链的环境中运行：

```powershell
.\native\hy2\build.ps1
```

脚本会依次执行 `go mod tidy`、`go test -v ./...`、静态交叉编译 `remoteflow-hy2.exe` 并以固定 gzip 头（`mtime=0`）封装到 `win-x64/remoteflow-hy2.exe.gz`。更新产物后，需同步更新 `src/RemoteFlow.Infrastructure.Windows/RemoteFlow.Infrastructure.Windows.csproj` 与 `Hy2EngineInstallation.cs` 中的长度和 SHA-256 常量。

## 许可证审计结论

本引擎的所有直接与传递依赖均已通过 `go version -m` 与 `go list -deps` 核对，全部为宽松开源协议（MIT / BSD-3-Clause / Apache-2.0）：

- `github.com/apernet/hysteria/core/v2` (`v2.14.1`) — MIT
- `github.com/apernet/quic-go` — MIT
- `github.com/quic-go/qpack` (`v0.6.0`) — MIT
- `github.com/andybalholm/brotli` (`v1.1.0`) — MIT
- `github.com/klauspost/compress` (`v1.20.2`) — BSD-3-Clause / Apache-2.0 / MIT
- `github.com/refraction-networking/utls` (`v1.8.2`) — BSD-3-Clause
- `go.yaml.in/yaml/v3` (`v3.0.5`) — MIT / Apache-2.0
- `golang.org/x/{crypto,exp,net,sys,text}` 与 Go 标准库 — BSD-3-Clause

不含 `sing-tun`、Wintun、WinDivert、VirtualBox USB 驱动或任何 GPL/LGPL 模块。
