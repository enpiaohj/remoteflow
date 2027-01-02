# 第三方组件清单（THIRD-PARTY-NOTICES）

RemoteFlow 按GPL-3.0 许可证发布。本文件列出随源码分发 / 运行时使用的第三方开源组件及其许可证，供合规披露。

> 各组件的许可证以**上游项目仓库内的许可证文本**为准，本清单仅为摘要。

## 运行时依赖（Windows / macOS 共享层）

| 组件 | 版本 | 许可证 | 用途 |
| --- | --- | --- | --- |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | MVVM 框架（源生成器） |
| Microsoft.Extensions.DependencyInjection / .Abstractions | 10.0.11 | MIT | 依赖注入 |
| Microsoft.Extensions.Logging / .Abstractions | 10.0.11 | MIT | 日志抽象 |
| Microsoft.Data.Sqlite | 10.0.11 | MIT | 本地 SQLite 存储 |
| Serilog | 4.4.0 | Apache-2.0 | 日志 |
| Serilog.Sinks.File | 7.0.0 | Apache-2.0 | 日志文件输出 |
| Serilog.Extensions.Logging | 10.0.0 | Apache-2.0 | Serilog 与 MEL 桥接 |
| SSH.NET (Renci.SshNet) | 2026.0.0 | MIT | SSH 协议 |
| Community.MarcusW.VncClient | 2.0.7 | MIT | VNC 协议 |
| Microsoft.Web.WebView2 | 1.0.4191.47 | MIT | SSH 终端宿主（xterm.js） |
| System.Security.Cryptography.ProtectedData | 10.0.11 | MIT | Windows DPAPI 凭据保护 |
| System.ServiceProcess.ServiceController | 10.0.11 | MIT | 反向隧道的 Windows 系统服务与状态查询 |

## Windows 平台

- **.NET Runtime / Windows Desktop Runtime**（.NET 10）—— MIT（.NET Foundation）
- **mstscax.dll（RDP ActiveX）** —— 随 Windows 系统组件提供，不随本应用分发，遵循 Microsoft Windows 许可条款。
- **xterm.js**（经 WebView2 内嵌资源加载，SSH 终端前端）—— MIT，https://xtermjs.org ；含官方组件 `@xterm/addon-web-links` 0.11.0（终端内网页链接识别）
- **libjpeg-turbo / TurboJPEG**（3.2.1，`turbojpeg.dll` 随程序分发，VNC Tight 编码的 JPEG 解码）—— IJG License + Modified (3-clause) BSD License，https://libjpeg-turbo.org ；来源与校验值见 `native/turbojpeg/README.md`，许可证全文见文末。
- **Fluent UI System Icons**（Microsoft，界面线性操作图标的矢量几何，由 `scripts/build-ui-icons.py` 生成 `Themes/UiIcons.xaml`）—— MIT，https://github.com/microsoft/fluentui-system-icons ；许可证全文见文末。
- **Virtual Display Driver（`MttVDD`）**（`VirtualDrivers/Virtual-Display-Driver` `24.12.24（INF 11.30.4.434）`，随 `RemoteFlow.Infrastructure.Windows.dll` 内嵌于 `RemoteFlow.WinStream.VirtualDisplayDriver.zip`，经 SignPath Foundation 代码签名的 Microsoft IddCx UMDF2 用户态虚拟显示器驱动，用于合盖笔记本与无头主机的高速画面零拷贝 GPU 采集）—— MIT，https://github.com/VirtualDrivers/Virtual-Display-Driver 。
- **FakerInput**（`Ryochan7/FakerInput` `v0.1.1`，随 `RemoteFlow.Infrastructure.Windows.dll` 内嵌于 `RemoteFlow.WinStream.FakerInputDriver.zip`，经 Ryodigi Solutions LLC 代码签名的 Microsoft UMDF2 用户态虚拟 HID 键鼠驱动，用于向 DirectInput 与游戏提供原生硬件级虚拟键鼠输入）—— MIT，https://github.com/Ryochan7/FakerInput 。

### Windows 网络加速内嵌组件（`remoteflow-hy2`）

本应用随 `RemoteFlow.Infrastructure.Windows.dll` 内嵌由 `native/hy2/` 源码构建的极简 Windows amd64 Hysteria2 系统代理客户端（`RemoteFlow.Acceleration.remoteflow-hy2.exe.gz`），仅使用宽松开源协议组件，不含任何内核/虚拟网卡驱动或 GPL/LGPL 模块；源码、构建脚本与校验值见 [`native/hy2/README.md`](native/hy2/README.md)：

| 组件 | 版本 | 许可证 | 用途 |
| --- | --- | --- | --- |
| `github.com/apernet/hysteria/core/v2` | v2.14.1 | MIT | Hysteria2 QUIC 客户端协议与 BBR/Brutal 拥塞控制 |
| `github.com/apernet/quic-go` | v0.65.1-0.20261109005002-2895f039137a | MIT | QUIC 传输层 |
| `github.com/quic-go/qpack` | v0.6.0 | MIT | HTTP/3 QPACK 头部压缩 |
| `github.com/refraction-networking/utls` | v1.8.2 | BSD-3-Clause | TLS 握手与指纹适配 |
| `github.com/andybalholm/brotli` | v1.1.0 | MIT | 压缩支持 |
| `github.com/klauspost/compress` | v1.20.2 | BSD-3-Clause / Apache-2.0 / MIT | 压缩支持 |
| `golang.org/x/{crypto,exp,net,sys,text}` 与 Go 标准库 | go1.27.5 | BSD-3-Clause | BLAKE2b、网络与运行库 |

## macOS 平台

- **Avalonia**（12.1.2，含 Avalonia.Desktop / Themes.Fluent / Controls.WebView）—— MIT
- **FreeRDP**（应用内嵌，`native/rdp/`）—— Apache-2.0，https://www.freerdp.com
- **OpenSSL**（FreeRDP 构建依赖，经 `native/rdp/build-openssl.sh` 获取）—— Apache-2.0
- **WKWebView / AppKit** —— 随 macOS 系统提供。

## 测试依赖

| 组件 | 版本 | 许可证 |
| --- | --- | --- |
| Microsoft.NET.Test.Sdk | 17.14.1 | MIT |
| xunit | 2.9.3 | Apache-2.0 |
| xunit.runner.visualstudio | 3.1.5 | Apache-2.0 |

## 版本来源

组件版本以仓库根 `Directory.Packages.props`（集中式包版本管理）为准；本清单版本号为撰写时的快照，升级依赖时请同步更新。

## 许可证全文

### Fluent UI System Icons

```
MIT License

Copyright (c) 2020 Microsoft Corporation

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### libjpeg-turbo

This software is based in part on the work of the Independent JPEG Group.

IJG License 全文见 `native/turbojpeg/README.ijg`。TurboJPEG API 部分适用以下 Modified (3-clause) BSD License：

```
Copyright (C) 2009-2026 D. R. Commander
Copyright (C) 2018-2023 Randy <randy408@protonmail.com>

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

- Redistributions of source code must retain the above copyright notice,
  this list of conditions and the following disclaimer.
- Redistributions in binary form must reproduce the above copyright notice,
  this list of conditions and the following disclaimer in the documentation
  and/or other materials provided with the distribution.
- Neither the name of the libjpeg-turbo Project nor the names of its
  contributors may be used to endorse or promote products derived from this
  software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS",
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
ARE DISCLAIMED.  IN NO EVENT SHALL THE COPYRIGHT HOLDERS OR CONTRIBUTORS BE
LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF
SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
POSSIBILITY OF SUCH DAMAGE.
```
