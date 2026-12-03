# RemoteFlow

> **统一远程连接工作台 · Unified Remote Connection Workspace**
> 让 RDP、SSH、VNC 进入同一个工作流：一个窗口管理主机、凭据与会话。

[![Release](https://img.shields.io/github/v/release/enpiaohj/remoteflow?label=release)](https://github.com/enpiaohj/remoteflow/releases/latest)
[![License](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2011%20%7C%20macOS%2013%2B-lightgrey)

RemoteFlow 是面向 IT 运维、系统管理员、开发与技术支持人员的开源桌面客户端，
提供 **Windows 版（WPF）** 与 **macOS 原生版（AppKit）**——两端共享同一套领域模型与
ViewModel（`RemoteFlow.Core` + `RemoteFlow.Presentation`），各自用平台原生 UI 呈现。

它把分散的 RDP 文件、PuTTY / 终端、VNC 客户端和记在 Excel 里的服务器清单，
收敛到一个现代、克制、启动快、连接路径短的工作台里。

**它不是** TeamViewer / AnyDesk 这类公网穿透远控产品，
而是解决「主机多、工具散、凭据重复配置、临时记录到处飞」的高频痛点。

## 目录

- [亮点](#亮点) · [截图](#截图) · [系统要求](#系统要求) · [下载与安装](#下载与安装) · [快速上手](#快速上手)
- [功能](#功能)：[会话与协议](#会话与协议) · [跳转主机、网关与网络](#跳转主机网关与网络) · [文件传输](#文件传输windows) · [连接工作台与资产](#连接工作台与资产) · [凭据与安全](#凭据与安全) · [外观与系统集成](#外观与系统集成)
- [反向隧道](#反向隧道从外面访问内网) · [云同步（可选）](#云同步可选) · [安全模型](#安全模型)
- [技术栈](#技术栈) · [解决方案结构](#解决方案结构) · [构建与运行](#构建与运行windows)
- [常见问题](#常见问题) · [反馈与贡献](#反馈与贡献) · [License](#license)

---

## 亮点

- **一个工作台，三种协议**：RDP / SSH / VNC 统一 Tab 外壳，多会话并行，切 Tab 不断开；
  标签栏就是标题栏，会话工具与标签同在一行，远程画面多出一整行空间。
- **随手就连（Windows）**：`Ctrl+K` 打开命令面板，一处搜设备、已开会话和操作；直接输入
  `ssh user@host`、`rdp host`、`host:port` 就能临时连接，不必先建设备。
- **打开就能继续**：首页列出常用设备、按天分组的最近连接（带在线状态）、分组概览与需要注意的事项，上面的数字都能点开；上次的会话可一键恢复。
- **主机与凭据分开管理**：账号密码 / 私钥建成凭据，多台主机共用，改密码只改一处；
  凭据页能看到「用在哪些设备」，并可一键把这些设备换成另一条凭据。
- **一眼找得到、点得到**：主机列表各列宽度固定、可拖动调整并记住，滚动时不跳动；协议、状态、分组、最近连接一行看全。
- **批量连接**：勾选多台主机一键连接，逐台打开并等待真正开始连接，失败的统一汇总、不连环弹框。
- **跳转主机与反向隧道（Windows）**：RDP / SSH / VNC / SFTP 可经一台 SSH 跳转主机到达内网目标，需要时一键“直接连接”；
  内网没有任何入站端口时，让内网的 Windows 计算机以系统服务主动连出到你的 SSH 服务器，再从外面经它访问内网服务。
- **完全全屏也不迷路**：三档全屏循环（`F11`），顶部悬浮胶囊可拖动 / 固定 / 自动隐藏，找不到工具条时按 `Ctrl+Alt+F12` 居中找回。
- **文件传输（Windows）**：SSH 会话内 SFTP 侧栏；也可不建会话直接对主机传文件，RDP 主机走 SMB 管理共享或 SFTP。
- **本地优先、安全默认**：不强制登录、不依赖云服务；密码与私钥由系统密钥库加密，连接库只存引用；SSH 主机密钥首次信任、变化强警告。
- **可选端到端加密云同步**：多设备同步连接与凭据，服务器只持有密文。

---

## 截图

> 连接工作台、深色主题、首页、凭据页的截图取自 Windows 版 v0.44.0（默认亚克力玻璃外观）；命令面板、右键菜单、设置、关于页沿用 v0.34.0 的截图，
> 界面细节以实际运行为准。图中的连接、主机名与凭据均为**演示数据**（主机一律是 `example.com`，几台演示主机指向本机回环地址以便显示「在线」）。

**连接工作台**——日常使用的主界面。标签栏就是标题栏：左上是 Logo 菜单，旁边的页面标签带下拉箭头，用来切换首页 / 连接工作台 / 虚拟化 / 凭据 / 设置。
左栏是「连接资源」（所有设备 / 收藏 / 最近连接，以及一键进入虚拟化、反向隧道、凭据）和带双色文件夹图标的分组树；
中间是连接列表，顶部是协议 / 标签 / 状态筛选与排序胶囊；列表每列右缘有拖动条，可调整列宽；右侧是详情面板：

![连接工作台：标题栏页面标签，左侧连接资源与分组树，中间连接列表，右侧详情面板](docs/images/readme-workbench.png)

| 首页 | 命令面板（`Ctrl+K`） |
| --- | --- |
| ![首页：数字栏、常用设备、按天分组的最近连接、分组与收藏](docs/images/readme-home.png) | ![命令面板：搜索设备与会话，输入地址可直接临时连接](docs/images/readme-command-palette.png) |
| 数字栏（设备、进行中的会话、今天的连接、需要注意、凭据与虚拟化主机直达）、常用设备、按天分组的最近连接（每台设备一条，带在线状态，一键连接 / 切换 / 重试），右栏是分组概览、收藏与需要注意的事项 | 一处搜设备、已开会话和操作（以 `>` 开头只搜操作）；直接输入地址即可临时连接，按端口推断协议，临时连接不保存设备也不记住密码 |

| 深色主题 | 凭据 |
| --- | --- |
| ![深色主题下的连接工作台](docs/images/readme-dark-workbench.png) | ![凭据页：左侧按类型分组，右侧账号信息与使用这条凭据的设备](docs/images/readme-credentials.png) |
| 浅色 / 深色 / 跟随系统 | 左边按类型分组；右边是账号信息（密码可显示 30 秒、复制后 30 秒清空剪贴板，SSH 私钥显示指纹）与「用在这些设备」，可一键全部换成另一条凭据 |

| 右键菜单 | 设置 |
| --- | --- |
| ![连接行右键菜单：连接、测试连接、文件传输、复制地址、编辑连接、创建副本、收藏、移动到分组、更改凭据、删除连接](docs/images/readme-context-menu.png) | ![设置页：主题、窗口材质与透明度](docs/images/readme-settings.png) |
| 全应用菜单统一分组与叫法，标注真实可用的快捷键，删除类操作用警示色并放在最后 | 主题、窗口材质（亚克力 / 云母 / 纯色）与透明度、日期时间格式、启动与托盘 |

**软件更新与关于**——位于「设置 → 关于」：版本信息、应用内检查与安装更新、隐私与数据说明：

![版本信息、软件更新与隐私说明](docs/images/readme-about.png)

远程会话（RDP / SSH / VNC）与文件传输界面需要连接真实主机，暂未提供截图。

---

## 系统要求

| | Windows | macOS |
| --- | --- | --- |
| 系统 | **Windows 11，x64**（开发与验证环境）；Windows 10 / Windows Server 未做系统验证，见下方说明 | macOS 13+ |
| 运行时 | 无需另装 .NET（单文件、自包含）；EXE 约 200 MB（zip 约 86 MB） | 见 [macOS 构建说明](#构建与运行macos) |
| SSH 终端 | 需要 [Microsoft Edge WebView2 运行时](https://developer.microsoft.com/microsoft-edge/webview2/)（Windows 11 通常已内置） | 系统自带 WKWebView |
| RDP | 使用系统自带的 `mstscax.dll`（远程桌面客户端组件） | 内嵌 FreeRDP |
| 玻璃外观 | 亚克力 / 云母需要 Windows 11 22H2+；不满足或系统关闭透明效果时显示为纯色，不影响功能 | — |
| 其他 | 放在有写入权限的目录（应用内更新需要）；本机 SQLite 数据与凭据加密保存在当前用户目录 | — |

默认端口：RDP 3389、SSH 22、VNC 5900；对 RDP 主机做「文件传输」走 SMB 时需要目标 445 端口可达。

**在较老的 Windows 上运行（Windows 10 之前 / Windows Server 2012 R2 等）**

以下来自用户反馈与推断，**没有在这些系统上做完整验证**，仅供参考：

- 启动时报「无法启动此程序，因为计算机中丢失 `api-ms-win-crt-*.dll`」：系统缺少通用 C 运行库（Universal CRT）。
  Windows Update 补到最新，或安装微软的 *Update for Universal C Runtime in Windows*（KB2999226）、
  [Visual C++ 2015–2022 可再发行组件（x64）](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)；
  Windows Server 2012 R2 上这些更新另有前置更新，以微软官方说明为准。
- .NET 10 对 Windows Server 2012 R2 是否仍在官方支持范围内未能确认，补完运行库后若仍无法启动，请以微软 .NET 10 系统要求为准。
- **Windows Server（含 2016、2019）**：通常不自带 WebView2 运行时，使用 SSH 终端前需安装[常青版独立安装程序（x64）](https://developer.microsoft.com/microsoft-edge/webview2/)。
  Windows Server 2016 还不自带 OpenSSH 客户端；在它上面使用“反向隧道”前需从微软 [Win32-OpenSSH](https://github.com/PowerShell/Win32-OpenSSH/releases) 下载并解压到 `C:\Program Files\OpenSSH`。
- WebView2 常青版运行时已不再支持 Windows Server 2012 R2 等较老系统，在这类系统上 **SSH 终端可能无法使用**；RDP / VNC 不依赖 WebView2。
- 界面图标自 v0.27.9 起全部是内置矢量图标，不再依赖 Windows 10/11 自带的 Segoe 图标字体（此前在 2012 R2 上会显示成方块）。
  用户反馈 Windows Server 2012 R2 上 RDP 可正常连接。

---

## 下载与安装

**Windows**（Windows 11，x64）

1. 到 [Releases](https://github.com/enpiaohj/remoteflow/releases/latest) 下载
   `RemoteFlow-v<版本>-win-x64.exe`（单文件、自包含，无需安装 .NET）。
   同一版本另有 `.zip`（仅包含同一份 EXE）和 `RemoteFlow-v<版本>-source.zip`（该版本的源码，由对应标签导出，不含 `releases/`）；终端资源已内嵌在程序中。
2. 放到一个**有写入权限的目录**后直接运行（放在 `Program Files` 下将无法使用应用内更新）。
3. SSH 终端依赖 [Microsoft Edge WebView2 运行时](https://developer.microsoft.com/microsoft-edge/webview2/)，Windows 11 通常已内置。

注意：

- 发布产物**没有代码签名**，首次运行时 Windows 可能提示「未知发布者」。每个版本的 SHA-256 记录在
  [CHANGELOG.md](CHANGELOG.md) 与对应的 Release 页面，可自行核对。
- **应用内更新**：在「设置 → 关于 → 软件更新」检查并安装；左上角 Logo 菜单与托盘菜单的「检查更新」也会直达这里。
  发现新版本后，标题栏 Logo 旁出现一个淡色的「新版本」小胶囊（版本号见悬停提示）：单击即下载，下载中胶囊里显示进度，下载完成后再单击一次重启完成更新（有打开的会话或传输时会先确认）；
  指向胶囊时右上角出现 ✕（本次不提示，仅隐藏到本次退出为止，下次启动仍会提示），右键可查看更新内容或取消下载，关于页仍可操作更新。
  更新后文件名跟随新版本，开机启动项与快捷方式自动指向新文件，名字带旧版本号的快捷方式一并改名；以前漏改的失效启动项与快捷方式，启动时自动修正。
- 开启「开机时启动」后，随系统启动时应用直接驻留托盘，手动打开才显示窗口。
- 反向隧道的“安装服务”只在**单文件发布版**上可用（服务运行的是安装时复制出的一份主程序）；从源码用 `dotnet run` 启动时该按钮会说明原因。
- 每个版本的变更见 [CHANGELOG.md](CHANGELOG.md)。

**macOS**（macOS 13+）

macOS 版是独立版本线，发布标签形如 `macos-v0.x.y`，在
[Releases 列表](https://github.com/enpiaohj/remoteflow/releases) 中查找带 `macOS` 字样的条目下载 DMG。
macOS 版的功能进度落后于 Windows 版：文件传输、应用内更新、统一右键菜单、批量连接逐台打开等
标注「Windows」的能力暂未提供。

---

## 快速上手

1. **换页**：点标题栏的页面标签（或它旁边的小箭头）弹出页面列表，`Ctrl+1`～`Ctrl+4` 直达首页 / 连接工作台 / 虚拟化 / 凭据，
   `Ctrl+,` 打开设置。从会话切到某个页面后，页面名称后面出现返回入口（箭头、设备图标和「返回 会话名」），`Alt+←` 同效。
2. **新建连接**：在「连接工作台」点「新建连接」（或标题栏「＋」、`Ctrl+N`），选择协议（RDP / SSH / VNC），填写主机与端口；
   可以先不指定凭据。点「保存并连接」直接开始。只想临时连一下：按 `Ctrl+K` 输入主机名或 IP，回车即连，之后可在首页「最近」里存为设备。
3. **管理凭据**：在「凭据」页新建账号（Windows 域 / 本地 / SSH 口令 / SSH 私钥 / VNC 口令），连接里选择引用即可。
   右键一条凭据可以「新建连接」（直接引用该凭据，连接名预填为账户名）或「创建副本」；在连接上右键「更改凭据」只改引用、不动凭据本身；
   在凭据详情里可把「用在这些设备」一键换成另一条同类凭据。
4. **连接**：双击或 `Enter`；鼠标指向某一行时，行尾会出现“连接”按钮。要连多台：点列表上方的清单图标进入批量选择，勾选后「批量连接」——
   会逐台打开，全部处理完后若有失败，会弹一条汇总（哪几台、什么原因），失败的会话仍在标签页里，可「重新连接」。
5. **调整列表**：拖动列头右缘的分隔线调整列宽，双击恢复默认；宽度会记住。点“名称 / 协议 / 状态 / 最近连接”列头排序。
6. **全屏与工具条**：`F11` 在「常规 → 窗口最大化 → 完全全屏」间循环。完全全屏下，把鼠标移到屏幕顶边胶囊所在位置即可唤出工具条；
   找不到时按 `Ctrl+Alt+F12`（或 `Ctrl+Alt+Home`）居中找回。胶囊上右键有「重新连接」等会话菜单。
7. **传文件**：连接行上的「文件传输」图标（或右键「文件传输…」）在新标签页打开；SSH 会话内也可用右侧 SFTP 侧栏；
   RDP 会话在标题栏会话工具的「更多」菜单（全屏时在胶囊上）里打开文件传输，PowerShell 会话也在这里。
8. **经跳转主机连接（Windows）**：先给跳转主机建一条直接连接的 SSH 连接并保存凭据；再编辑目标连接，在“网络”页签的“跳转主机”里选它。
   列表里这类连接带跳转图标，详情里的“连接路径”显示为 `本机 → 跳转主机 → 目标`；人在内网时可右键选“直接连接”，仅本次不经跳转主机。
9. **从外面访问内网（Windows）**：左栏“连接资源”下的“反向隧道”→“新建隧道”→“安装服务”，详见 [反向隧道](#反向隧道从外面访问内网)。
10. **更新**：「设置 → 关于 → 软件更新」。

---

## 功能

标注「Windows」的能力只在 Windows 版提供；未标注的两端都有。

### 会话与协议

**多会话与标签**

- RDP / SSH / VNC（含 macOS 屏幕共享）统一 Tab 外壳，多会话并行；折叠的会话选择器显示会话数并可直接关闭当前会话。
- 标签即标题栏（Windows）：页面标签与会话标签在标题栏一行；选中会话时，连接质量、文件传输、更多、最大化、全屏等会话工具放在标题栏右侧，不再单独占一行；会话太多放不下时折叠成会话选择器。
- 会话标签、下拉列表与折叠头部在名字前显示类型标记：与主机列表同一套立体协议图标加缩写（`RDP` / `SSH` / `VNC` / `PS`）；悬停提示显示名称、协议、主机与端口、本次连接实际使用的账号和状态（未提供账号时明确标注）。
- 返回会话（Windows）：从会话切到首页、工作台、凭据、虚拟化或设置后，页面名称后面出现返回入口（箭头、目的地图标和「返回 会话名」），`Alt+←` / 鼠标侧键「后退」同效；从工作台左栏跳到凭据或虚拟化时则是「连接工作台」，只显示最近的那个来处。
- 首页的数字与提醒（Windows）：数字栏每一项都可点（全部设备、进行中的会话、今天的连接、需要注意、凭据、虚拟化），分组行打开工作台并选中该分组；工作台与虚拟化页标题旁的统计、底部状态栏两端同样可点。从首页跳过去的页面带“首页”返回。
- 需要注意：连接失败的设备、超过 180 天未更新的凭据逐条列出，点一条直接定位到它；可单条忽略或全部忽略，同一设备再次失败或凭据再次过期时重新提醒。
- 恢复上次的会话：启动时不弹框；首页顶部的卡片可全部恢复、单个恢复或不恢复；也可在设置里开启「启动时自动恢复上次的会话」（默认关闭）。
- 会话生命周期：统一状态机与资源清理，断线可见状态，重连不残留；关闭主窗口或托盘退出且有活动会话时先确认。
- 实时状态同步：首页 / 列表 / 详情 / 托盘 / 状态栏随会话实时一致；连接成功后「最近连接」立即更新；
  首页与工作台按主机做轻量 TCP 在线探测（同一台设备只探测一次），状态统一显示为「在线 / 离线」，有会话时显示「已连接 / 连接中 / 异常」。

**命令面板与快速连接（Windows）**

`Ctrl+K` 或点标题栏搜索框：一处搜设备、已开会话与操作（以 `>` 开头只搜操作）。直接输入地址即可临时连接，
支持 `ssh user@host`、`rdp host`、`vnc host:5901`、`ps host`、`host:port`、`[IPv6]:port` 等写法，按端口推断协议；
临时连接不保存设备、凭据对话框不提供「记住」，记录出现在首页「最近」，可「存为设备」。

**全屏**

- 三档：常规 → 窗口最大化（保留标题栏）→ 完全全屏，`F11` 逐档循环。
- 悬浮胶囊工具条盖在原生画面之上，可拖动（仅沿屏幕顶部横向）/ 固定 / 自动隐藏；仅在胶囊所在位置的顶边呼出，`Ctrl+Alt+F12` / `Ctrl+Alt+Home` 居中找回；带右键菜单。
- 会话中断时显示带「重新连接 / 关闭会话 / 退出全屏」的恢复卡片。

**批量连接（Windows）**

勾选多台逐台打开：每个会话保持选中、等它真正开始连接再开下一个，不会停在「准备中」；达到并发上限提前停止；结束后统一汇总失败原因，不连环弹框。

**RDP**

- 会话工具「更多」菜单：发送 `Ctrl+Alt+Del`、启动远端任务管理器、缩放 / 适应窗口、文件传输、在此主机上打开 PowerShell 会话。
- Windows 版按本机 DPI 协商远端缩放，登录、跨屏与切回会话后同步显示；按连接设置颜色深度（32 / 24 / 16 / 15 位）；兼容 Windows Server 2003 等较老系统。
- 可勾选“连接到管理员会话”（等同 `mstsc /admin`），可设置远程桌面网关（见下节）。

**SSH 终端**

- 密码 / 私钥 / 键盘交互认证（含验证码二次验证）；可选 UTF-8、GBK、GB18030、Big5、ISO-8859-1 编码。
- xterm.js（WebView2 / WKWebView 承载）：WebGL 渲染、七套主题（含与 PowerShell 会话一致的 Campbell）、字体 / 字号、
  右键菜单（复制 / 粘贴 / 粘贴选中 / 查找 / 清屏）、输出内搜索（`Ctrl+Shift+F`）、粘贴安全（多行 / 大文本确认）、括号粘贴开关、中文输入法直输。
- Windows 版另有：`Ctrl+Shift+C` / `Ctrl+Shift+V` 复制粘贴；Shift+Enter 发送换行符（在 Claude Code、Codex 等命令行工具中换行而不提交，可关）；
  网址与 OSC 8 超链接按住 Ctrl 单击打开（悬停显示实际网址，只打开 http / https）；远端经 OSC 52 写入本机剪贴板（仅限正在查看的会话，远端不能读取，可关）。
- 连接稳定性：SSH / VNC 会话意外中断后自动重新连接（最多 5 次，可关闭，不重发输入）；终端组件崩溃后自动重建并回填输出（Windows）。
- 终端提醒（Windows）：后台的 SSH / PowerShell 会话发出响铃、OSC 9 或 OSC 777 通知时，标签显示提醒标记；应用程序不在前台时闪烁任务栏并可发送 Windows 通知；切到该会话即清除，可在「设置 → 常规」关闭。

**VNC**

三档缩放（等比 / 拉伸 / 1:1）、本地零延迟光标、剪贴板远端→本机；Windows 版支持本机→远端（画面取得焦点时发送本机剪贴板，按连接开关，已有连接默认关）。
VNC 剪贴板协议只能传 Latin-1 字符，中文等内容不发送，可改用「更多会话操作 → 将剪贴板内容作为键盘输入发送」（能否识别取决于远端服务器）。

**PowerShell 会话（Windows）**

- 在远程桌面（RDP 类型）主机上另开 PowerShell 远程会话：连接行 / 首页右键菜单「PowerShell 会话」，或远程桌面会话工具条按钮。沿用该连接的主机地址与凭据，走 WinRM（HTTP 5985，暂不支持 HTTPS）。
- 终端外观与 Windows 11 自带终端的默认值一致（Campbell 黑底配色、Cascadia Mono 12 磅、竖线光标），不随应用深浅主题与 SSH 终端设置变化。
- 由系统自带的 `powershell.exe` 执行，一旦离开远程会话进程立即结束，不会回到本机命令行；密码经一次性管道传递，远程命令不写入本机 PowerShell 历史。表格按连接那一刻的终端宽度排版，调整窗口后需重新连接才会更新。
- 目标须已启用 PowerShell 远程（`Enable-PSRemoting`），账号须有远程管理权限。Windows Server 默认已启用，Windows 10 / 11 默认未启用。
- **信任列表**：用 IP 或非域环境连接时，Windows 要求目标在本机的 TrustedHosts 里。首次遇到时应用自动把**这一个地址**追加进去（不覆盖原有条目，从不写通配符），经 Windows 管理员确认框授权后自动重连，每台电脑一次；取消则不改动。
  该设置对本机所有用户生效，且列表中的主机不会被验证身份，请只连接可信网络中你认识的电脑。目标是本机时改走 `localhost`，无需信任列表。
- **远程启用**：因 WinRM 端口不通而失败时，可点「远程启用 PowerShell 远程…」：先经 WMI（DCOM）**只读检查**目标，说明将发生的改动并征得确认后，在目标上执行 `Enable-PSRemoting`，最后报告结果与撤销方法。
  目标有「公用」类别网络时不做任何改动；需要目标管理员账号且 RPC / WMI 可达。非域电脑上 `Enable-PSRemoting` 可能设置 `LocalAccountTokenFilterPolicy=1`：目标未开启 UAC 时自动恢复原状，否则保留并说明原因与恢复命令；非域电脑开启 UAC 时本地管理员账户（内置 Administrator 除外）通常无法远程管理，只能到目标上手动启用。
- WinRM 不支持需要交互式终端的应用程序（例如 Claude、Codex 和 Vim），请改用 SSH 连接。

**其他**

- 连接测试：统一对话框，DNS / Ping / TCP 三步诊断，失败给原因与详情。
- 连接质量详情：标题栏会话工具 / 全屏胶囊的状态入口打开，显示连接状态、会话时长、重连次数、质量指标，可重新检测。
- 关机与重启（Windows）：会话标签与紧凑选择器的右键菜单提供「关机…」「重启…」，执行前确认目标。SSH 仅支持 Linux，目标须提供 `shutdown` 命令，账号须为 root 或具有对应命令的免密 sudo 权限；VMware 控制台通过正常运行的 VMware Tools 执行来宾关机 / 重启；普通 RDP / VNC 会话不支持。
- 错误提示（Windows）：连接失败时错误框可滚动、可「复制全部」；PowerShell 的处理命令可单独复制并附风险与撤销方法，系统原始报错默认折叠。

### 跳转主机、网关与网络

- **SSH 跳转主机（Windows）**：任一 RDP / SSH / VNC 连接可在连接编辑器的“网络”页签中选择一条 SSH 连接作为跳转主机（一级）：先登录跳转主机，再经本机端口转发连接目标；SFTP 文件传输同样适用。
  - 跳转主机与目标的主机密钥分别按各自的真实地址校验。
  - 列表中这类连接带跳转图标（悬停查看跳转主机与目标），会话标签带同样的小图标；详情面板的“连接路径”显示为 `本机 → 跳转主机 → 目标`，地址与端口在悬停提示里。
  - 列表中的在线状态探测的是跳转主机（悬停状态时说明），目标本身无法从本机检测。
  - **直接连接**：设置了跳转主机的连接不会自动改为直连；人在内网时右键选“直接连接”，仅本次生效、不改连接设置，会话标签上没有跳转标记的就是直连（目标是 `127.0.0.1` 等回环地址的连接不提供此项）。
  - 经跳转主机时不支持 SMB 文件传输、PowerShell 会话和虚拟机控制台。
  - 远程桌面经转发连接的是本机 `127.x.y.z` 地址（每个目标固定且互不相同），因此可能出现证书名称不匹配的提示；会话存续期间本机其他进程也能访问该转发端口（与 `ssh -L` 相同）。
- **RD 网关与管理员会话（Windows）**：RDP 连接可设置远程桌面网关（始终使用 / 本地地址直连），网关凭据可与远程计算机相同或另选一条。
- **网络唤醒（Windows）**：连接右键菜单“网络唤醒”：从各网络接口发送唤醒数据包，可选在计算机可访问后自动连接（最多等 3 分钟，可取消）。物理地址在连接编辑器的“网络”页签中填写，计算机在线且同一子网时可“从网络读取”。
- **反向隧道（Windows）**：见 [反向隧道](#反向隧道从外面访问内网)。

### 文件传输（Windows）

- SSH 会话内右侧 SFTP 侧栏；也可**不建会话**，在主窗口 Tab 里直接对主机传文件（SSH 走 SFTP，RDP 主机走 **SMB 管理共享**或 SFTP，按连接选择，VNC 不支持）。
- 浏览 / 上传下载文件与文件夹 / 进度队列与取消 / 新建、重命名、删除 / 覆盖确认 / 复制路径。
- 下载先写 `.rfpart` 再原子改名、远端文件名净化防路径穿越、不跟随符号链接。
- SFTP / SMB 通道未在全部环境验证，macOS 版暂无（详见 [文件传输说明](docs/2026-09-30-RemoteFlow-v0.24.0-文件传输说明-v1.1.md)）。

### 连接工作台与资产

**列表与详情**

- 列：名称 / IP·主机 / 协议 / 标签 / 分组 / 状态 / 最近连接 / 操作。窗口变窄时按优先级收起次要列（标签 → 分组 → 最近连接 → 协议 → 主机），名称、状态与操作始终保留。
- **列宽固定、可拖动**：每列右缘有分隔线，拖动调整、双击恢复默认，宽度保存在设置里。没拖过的列按整个列表里最长的内容取宽，所以滚动时列不会跳动；窗口有富余时只在主机、分组、标签三列上略微放宽。
- 行内按钮：“编辑”“文件传输”“收藏”“更多”常驻显示；“连接”在鼠标指向该行时出现，也可双击行或按 `Enter`。
- 协议 / 标签 / 状态筛选（胶囊式，可一键清除）与点列头排序；工作台页内搜索按名称、IP、分组、标签、备注即时过滤（`Ctrl+F`），跨页面搜设备、会话与操作用命令面板（`Ctrl+K`）。
- 右侧详情面板：主机、端口、连接路径、协议、分组、标签、凭据、备注、使用信息与最近活动。

**组织与批量操作**

- 多级分组、跨分组标签、收藏、连接历史；永久内置「我的设备」「未分组」，自定义分组可选 12 种组织图标（双色实心文件夹，每个预置图标有固定颜色；「我的设备」用全彩设备图标），标签支持图标 + 颜色（详见 [分组、标签与图标说明](docs/2026-09-27-RemoteFlow-v0.21.0-分组标签图标与状态刷新说明-v1.0.md)）。
- 批量操作：批量连接、收藏、移动分组、加减标签、删除。
- 新建 / 编辑 / 创建副本 / 删除；工作台左栏「连接资源」下可一键进入虚拟化、反向隧道与凭据。

**导入 / 导出**

连接 CSV（不含 Secret）、凭据加密备份 `.rfbackup`（AES-256-GCM + PBKDF2）；Windows 版还可从 OpenSSH `config`（含一级 ProxyJump）、`.rdp` 文件和“远程桌面连接”记录导入：先预览再写入，不读取任何密码，账户名能唯一对应已有凭据时自动关联，否则写入备注。

**统一的右键菜单与对话框（Windows）**

- 全应用右键菜单遵循同一约定：分组顺序固定、破坏性操作用警示色并放在最后、动作带图标；连接 / 首页 / 会话标签 / 文件传输标签 / 凭据 / 分组 / 文件列表均有对应菜单，列表空白处也有新建入口；标注的快捷键（`Enter` / `F2` / `Del` / `F11` / `Ctrl+W`）都是真实绑定（详见 [在线更新与右键菜单说明](docs/2026-10-13-RemoteFlow-v0.25.0-在线更新与右键菜单说明-v1.2.md)）。
- 编辑类对话框（连接、凭据、分组、标签、虚拟化来源、反向隧道）没改动内容时按 `Esc` 或点“取消”直接关闭；改过内容后先询问“放弃更改？”，可选“继续编辑”；下拉框展开时 `Esc` 只收起下拉框。

### 凭据与安全

- **凭据管理**：类型为 Windows 域 / 本地 / SSH 口令 / SSH 私钥 / VNC 口令；主从视图——左边按类型分组（超过 180 天未更新有提示），右边是账号信息（创建时间、最近使用、SSH 私钥指纹）与「用在这些设备」（可直接连接、在工作台中显示、一键全部换成另一条同类凭据）。
  密码「显示」30 秒后自动隐藏、「复制」30 秒后清空剪贴板；支持**创建副本**（Secret 另存一份）、**新建连接**（直接引用此凭据）、连接上**更改凭据**、批量更改类型 / 删除；列表空白处右键可直接新建凭据或主机。
- **Credential Vault**：密码 / 私钥由平台密钥库加密单独保存（Windows DPAPI / macOS Keychain），连接库只存引用；界面默认不显示已保存的 Secret，视图模型不保留明文；密码框聚焦且开启大写锁定时给出提示。
- **SSH Host Key 校验**：首次连接记录指纹（TOFU），指纹变化时强警告，杜绝无感中间人。
- **本地优先**：不强制登录、不依赖云服务即可完整使用。

### 外观与系统集成

- **统一视觉语言**：程序图标为蓝宝石质感的立体双箭头；12 种设备类型矢量图标（与协议正交）、立体多色协议图标（RDP 蓝紫显示器 / SSH 绿色终端 / VNC 紫色显示器 / PowerShell 蓝色终端，列表、会话标签与命令面板通用）、页面标签、连接资源栏、虚拟化来源（ESXi / vCenter）与设置数据行同套彩色图标、全应用一致的状态色；
  操作图标统一为 Fluent 线性图标，凭据类型 / 设置分区使用彩色身份图标（详见 [图标体系说明](docs/2026-09-27-RemoteFlow-v0.23.0-图标体系说明-v1.0.md)）。
- **深浅主题**：浅色 / 深色 / 跟随系统（默认跟随系统）。
- **玻璃外观**：Windows 11 22H2+ 系统材质：亚克力 / 云母 / 纯色可选，透明度 0–100% 可调；对话框统一亚克力（详见 [玻璃外观说明](docs/2026-09-27-RemoteFlow-v0.22.0-玻璃外观说明-v1.0.md)）。
- **托盘控制**：托盘菜单与应用内菜单同一套样式：打开 / 隐藏、新建连接（预选协议）、最近连接、活动会话（可断开全部）、设置、开机启动、检查更新、退出；
  悬停提示显示版本号、各状态的会话数和会话名；双击托盘图标显示 / 隐藏；开启「关闭窗口时最小化到通知区域」时，托盘退出也会先确认活动会话；随系统启动时直接驻留托盘。
- **应用内更新（Windows）**：「设置 → 关于 → 软件更新」检查、下载并更新。**「自动检查更新」默认开启**（可关闭），启动约 8 秒后及运行期间每隔 4 小时访问 GitHub 检查，只提示、不自动下载；
  下载后校验大小与 SHA-256，退出时落地，文件名跟随新版本；落地失败不影响现有安装并在下次启动提示；产物未做代码签名；发布附带 SHA-256 的 zip 时下载 zip，校验后解压。

---

## 反向隧道：从外面访问内网

适用场景：内网的计算机不对外发布任何端口，但你有一台能从外面访问的 Linux SSH 服务器（称“中转服务器”，例如放在公网或能被外部访问的工位机）。
让内网计算机**主动**连到中转服务器，把指定的内网服务发布成中转服务器上的回环端口；你在外面登录中转服务器，再经它访问这些服务。仅 Windows 版，且服务只能装在运行 RemoteFlow 的这台 Windows 计算机上。

```
内网计算机 ──主动连出（ssh -R）──▶ 中转服务器（Linux）◀──作为跳转主机── 外部计算机
 装隧道服务                      服务只监听 127.0.0.1                 连接 127.0.0.1:中转端口
```

### 开始之前

| 项 | 要求 |
| --- | --- |
| 内网计算机 | Windows，运行单文件发布版 RemoteFlow；有 OpenSSH 客户端（Windows 10 / 11、Server 2019 自带；Server 2016 需自行安装到 `C:\Program Files\OpenSSH`）；有管理员权限（安装、卸载、启动、停止时有管理员确认框） |
| 中转服务器 | Linux，OpenSSH 7.8 或更高（需要 `permitlisten`）；在 RemoteFlow 里已有一条**直接连接**（不经跳转主机）的 SSH 连接，并保存了凭据（密码或私钥都可以，安装时只用它登录一次写入公钥） |
| 账号 | 建议为隧道单独建一个服务器账号，不要用日常管理员账号 |
| 网络 | 内网计算机能访问中转服务器的 SSH 端口；你所在网络的管理规定允许这样做 |

### 步骤

1. **新建隧道**：“反向隧道”页右上角“新建隧道”。填名称，选中转服务器，勾选要发布的服务（远程桌面 3389、SSH 22、VNC 5900、HTTPS 443，或自定义地址与端口）。“中转端口”是服务在中转服务器回环地址上的端口，默认建议为目标端口加 10000，不低于 1024。
2. **安装服务**：点“安装服务”，在管理员确认框中选“是”。RemoteFlow 会依次：登录中转服务器并核对端口没被占用 → 在本机生成这条隧道专用的 ed25519 密钥 → 把公钥写到中转服务器上 → 在本机安装并启动系统服务 → 等待端口真正开始监听。取消或失败时会撤销已写入的公钥。
3. **检查状态**：点“检查状态”登录中转服务器核对每个端口是否在监听；未监听时会附上服务日志。列表上的状态只反映本机服务：正在运行 / 等待重试 / 已停止 / 未安装。
4. **在外部计算机上新建连接**：主机填 `127.0.0.1`，端口填“中转端口”，在连接编辑器“网络”页签里把中转服务器选为**跳转主机**，协议按服务选择。
   不能把主机直接填成中转服务器的地址：隧道只监听它自己的回环地址。

### 系统服务

- 名称 `remoteflow-tunnel-…`，自动启动，以 `LOCAL SERVICE` 运行，无需登录；断开后几秒起按递增间隔（最长 60 秒）自动重连，运行中也能看日志。
- 运行的是安装时复制到 `C:\Program Files\RemoteFlow\TunnelService` 的一份主程序（约 200 MB），由它启动并监护系统自带 `ssh.exe`。**更新 RemoteFlow 后要点“重新安装”**，服务才会换成新版本；改了隧道设置同样需要重新安装。
- “停止”后重启计算机也保持停止，点“启动”才恢复。计算机睡眠时隧道中断。
- 早期开发版装的计划任务显示为“旧版任务，请重新安装”，重新安装即迁移。
- 卸载：先卸载本机服务，再删除中转服务器上的授权；中转服务器暂时连不上时会提示残留的那一行，可稍后手动删除。**卸载 RemoteFlow 或清除数据前，请先在此页卸载隧道服务。**

### 安全

- 服务使用本机新生成的专用密钥，不保存服务器密码，并固定中转服务器的主机密钥。
- 中转服务器上写入的公钥带 `restrict`、强制命令 `/bin/false`、`permitopen` 与 `permitlisten`：只能监听指定的回环端口，不能执行命令、打开终端、做 SFTP，也不能用 `-L` 访问其他地址。
- 隧道只监听 `127.0.0.1`。能登录中转服务器的人可以访问这些端口，所以**中转服务器的 SSH 账号就是访问内网服务的钥匙**，请只允许密钥登录（见下方常见问题）。
- 服务目录与配置权限收紧为仅系统和管理员可写。

### 限制

- 目前只支持把服务装在 Windows；内网 Linux 计算机暂不支持。中转服务器必须是 Linux。
- 所有流量都经过中转服务器，速度取决于它的网络带宽；不会自动打洞直连。
- 目标地址与中转服务器地址都不是 IPv6 字面地址时，服务只使用 IPv4（规避 Windows 版 `ssh.exe` 的转发问题）。
- Windows Server 2016、长时间运行与断网恢复、开机自启在真实环境中的表现尚未充分验证；遇到问题请附上“检查状态”里的服务日志反馈。

---

## 云同步（可选）

RemoteFlow 本地优先，所有功能无需联网即可使用。可选启用 **AppsCloud 云同步**
（端到端加密），在多台设备间同步连接与凭据：

- 内置的**体验服务器**为 `https://sync.appscloud.cn/`（应用默认值），开箱即可注册试用；
- 也可以自建 AppsCloud 服务端，在「设置 → 云同步 → 使用自定义服务地址」中指向自己的部署；
- 除你发起的远程连接、显式启用的云同步，以及检查更新（手动点击，或默认开启、可关闭的「自动检查更新」：启动时及每隔 4 小时）时访问 GitHub 发布页外，应用不向任何第三方发送数据，亦不含遥测。

### 加密与同步原理

同步内容在**客户端加密后才上传**，服务器自始至终只持有密文与元数据（ID、版本号、时间戳），
无法读取任何连接配置或凭据：

- **密钥层级**：数据密钥（VMK，256-bit 随机生成，与你的口令无函数关系）→
  由口令或 Recovery Key 经 *PBKDF2-SHA256 → KEK → AES-256-GCM* 包装成「信封」存储。
  口令只用于解开信封，**不是**加密数据的钥匙——改口令无需重加密数据，丢口令可用 Recovery Key 恢复。
- **认证与解密分离**：登录时客户端自行把口令派生为认证密钥（PBKDF2-SHA256，盐 = 账号）后再提交，
  服务器拿不到明文口令，因此**服务器自身也无法解开你的 Vault**——不存在「平台恢复」后门。
- **字段级加密**：每条实体（连接 / 凭据 / 分组 / 标签）由 HKDF-SHA256 从 VMK 派生独立密钥，
  以 AES-256-GCM 加密；Nonce 每次随机生成，并绑定实体上下文作为 AAD，防止密文被挪用或拼接。
  凭据 Secret（密码 / 私钥）本体同样以密文形式同步，服务器与中间网络均不可见。
- **本地密钥保护**：VMK 在内存中使用后立即清零；持久缓存经平台密钥库保护
  （Windows DPAPI / macOS Keychain），只在本机、本账户下可解。
- **新设备接入**：需已有设备批准，或使用 Recovery Key 解锁——没有绕过这两个入口的途径。

**同步逻辑**：本地变更先进入 Outbox 队列（只记实体引用，不含明文），推送时才从业务存储
即时读取并加密上传；按游标增量拉取。冲突采用**乐观并发 + 字段级 Last-Write-Win**：
每个实体带版本号，版本不匹配时按字段时间戳取较新值，避免整条覆盖。
各端可离线工作，联网后自动补齐。

---

## 安全模型

- Secret 不明文持久化，不进普通日志，不随导出文件导出；UI 默认不显示密码。
- `Credential` 只保存 `SecretReference` 引用键；明文由平台 Vault 在建立连接的瞬间解析，用后立即释放。
- 日志脱敏有两道防线：调用方不传 Secret + `SecretRedactingEnricher` 兜底遮蔽疑似敏感属性。
- SSH Host Key 首次提示（TOFU）、变化强警告；证书 / Host Key 异常必须可见，不静默忽略。
- 公开仓库不包含任何内网地址、主机名或内部运维文档；发布产物的 SHA-256 公开可核对。
- 反向隧道的服务器公钥受限（仅可监听指定回环端口，不能执行命令）、服务使用专用密钥并固定主机密钥；隧道设置保存在数据目录的 `tunnels.json`（不含密钥），随本地备份一起复制。
- 安全问题的负责任披露见 [SECURITY.md](SECURITY.md)。

---

## 技术栈

| 层 | Windows | macOS |
| --- | --- | --- |
| 平台 | Windows 11（兼容 Windows Server 管理场景） | macOS 13+ |
| Runtime | .NET 10 LTS | .NET 10 LTS（`net10.0-macos`） |
| UI | WPF + MVVM（CommunityToolkit.Mvvm） | 原生 AppKit（.NET for macOS），共用同一套 ViewModel |
| 凭据保护 | Windows DPAPI（`ProtectedData`） | macOS Keychain |
| RDP | 系统 `mstscax.dll` RDP Client ActiveX | 应用内嵌 FreeRDP（自建带 Display Control 通道） |
| 终端 | WebView2 + xterm.js | WKWebView + xterm.js |
| 发布形态 | win-x64 Self-contained 单文件 | arm64 / x64 DMG |

**跨平台共用**：.NET 10 · SQLite（Microsoft.Data.Sqlite）· Serilog（结构化 + Secret 脱敏 Enricher）·
SSH.NET（SSH 协议层）· xterm.js（终端渲染）· Community.MarcusW.VncClient（纯托管 RFB）。

---

## 解决方案结构

```
RemoteFlow.slnx  （不含 RemoteFlow.App.Mac —— net10.0-macos 无法跨平台构建，作为独立叶子）
├─ src/
│  ├─ RemoteFlow.Core/                   # 领域模型 + 抽象接口（平台无关，net10.0；含反向隧道定义与校验）
│  ├─ RemoteFlow.Application/            # 应用服务 / Use Case（SessionManager、搜索、导入导出、分组、凭据、文件传输队列）
│  ├─ RemoteFlow.Presentation/           # 平台无关的 ViewModel + 视图无关服务 —— 两端 UI 都绑这一层
│  ├─ RemoteFlow.Infrastructure/         # 跨平台基础设施基座（含应用内更新的发布源查询与下载校验）
│  ├─ RemoteFlow.Infrastructure.Windows/ # SQLite 仓储、DPAPI Vault、开机启动、SMB 文件系统、反向隧道系统服务（Windows）
│  ├─ RemoteFlow.Infrastructure.Mac/     # Keychain Vault、LaunchAgent（macOS）
│  ├─ RemoteFlow.Protocol.Rdp/           # RDP ActiveX 互操作与会话（Windows）
│  ├─ RemoteFlow.Protocol.Rdp.Mac/       # FreeRDP 封装与会话（macOS）
│  ├─ RemoteFlow.Protocol.Ssh/           # SSH 协议层 + SFTP 文件系统 + 跳转主机路由（协议与终端渲染分离，跨平台）
│  ├─ RemoteFlow.Protocol.PowerShell/    # PowerShell 远程会话：伪终端承载系统 powershell.exe（仅 Windows）
│  ├─ RemoteFlow.Protocol.Vnc/           # VNC / RFB 会话与渲染目标（跨平台）
│  ├─ RemoteFlow.App/                    # WPF UI / Startup / Composition Root（Windows）
│  └─ RemoteFlow.App.Mac/                # AppKit UI / Composition Root（macOS）
├─ native/rdp/                           # FreeRDP 自建脚本 + C ABI 封装 shim（macOS RDP）
└─ tests/
   ├─ RemoteFlow.Core.Tests/             # 领域 + 搜索 + CSV 解析单元测试
   ├─ RemoteFlow.IntegrationTests/       # 共享层集成测试（SQLite / Vault / 服务 / VM）
   ├─ RemoteFlow.IntegrationTests.Windows/ # Windows 专属集成测试（含 WPF 视图回归）
   └─ RemoteFlow.IntegrationTests.Mac/     # macOS 专属集成测试
```

架构依赖方向始终为 `UI(App / App.Mac) → Presentation → Application → Core ← Infrastructure.* / Protocol.*`。
UI 只做视图构造 + 平台互操作，逻辑一律下沉到 ViewModel。
协议 Provider 通过 `IConnectionProvider` 抽象注册，后续新增 Web / PowerShell 等协议只需追加一个实现；
文件传输通道（SFTP / SMB）通过 `IRemoteFileSystemFactory` 注册，新增通道同样只需追加一个工厂。

---

## 构建与运行（Windows）

前置：Windows 11 + [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。
SSH 终端需要 [Microsoft Edge WebView2 运行时](https://developer.microsoft.com/microsoft-edge/webview2/)
（Windows 11 通常已内置）。

```powershell
# 还原 + 构建全解决方案（slnx 不含 App.Mac）
dotnet build

# 运行 Windows 版
dotnet run --project src/RemoteFlow.App

# 隔离运行：数据库 / 保险库 / 设置 / 日志全部落在指定目录，不碰真实数据，也不与已在运行的实例互斥
$env:REMOTEFLOW_DATA_DIR = 'D:\Temp\rf-demo\data'; dotnet run --project src/RemoteFlow.App

# 测试（共享 + Windows 专属；App.Mac 相关测试在 Windows 上会 skip）
dotnet test tests/RemoteFlow.Core.Tests
dotnet test tests/RemoteFlow.IntegrationTests
dotnet test tests/RemoteFlow.IntegrationTests.Windows

# 发布 win-x64 单文件
dotnet publish src/RemoteFlow.App -c Release -r win-x64

# 本地发布门禁：Release 构建 + 全部测试 + 发布单文件并启动自检（输出目录必须不存在）
pwsh scripts/release-check.ps1 -OutputDirectory D:\temp\release-check

# 重新生成程序图标（Windows .ico / Logo PNG + macOS iconset / .icns）
# 设计源：scripts/appicon/AppIcon.xaml（大尺寸）与 AppIcon-small.xaml（16 / 24 / 32 px），
# 两份都由 scripts/appicon/gen_icon_xaml.py 生成：改图形改它，再运行下面的打包脚本
# 仅 Windows：需 Python 3 + Pillow 与 PowerShell 7（用 WPF 从矢量渲染各尺寸）
python scripts/build-appicon.py          # 生成并自校验
python scripts/build-appicon.py --check  # 只校验

# 重新生成线性操作图标 Themes/UiIcons.xaml（Fluent UI System Icons，需联网拉取 SVG）
python scripts/build-ui-icons.py          # 生成
python scripts/build-ui-icons.py --check  # 只校验键齐全
```

彩色的设备 / 协议 / 身份图标是手写的 WPF 矢量（`Themes/DeviceIcons.xaml`、`Themes/IdentityIcons.xaml`），不由脚本生成。

应用数据默认位于 `%LOCALAPPDATA%\RemoteFlow\`：

| 文件 | 内容 |
| --- | --- |
| `remoteflow.db` | 连接、分组、标签、历史、凭据**元数据**（SQLite，WAL） |
| `vault.dat` | Secret 密文（Windows DPAPI），与数据库分离 |
| `settings.json` | 应用设置（原子写入），含列表列宽等界面偏好 |
| `tunnels.json` | 反向隧道设置（不含密钥） |
| `logs/` | 按天滚动的结构化日志（不含任何 Secret） |

> 备份时请同时保留 `remoteflow.db` 与 Secret 存储；后者只能在**同一账户 / 同一台机器**下解密。

## 构建与运行（macOS）

需要 macOS 13+ 与 .NET 10 SDK（含 macOS workload）。

```bash
# 一次性：自建带 Display Control 通道的 FreeRDP（动态分辨率靠它），约 5 分钟
native/rdp/build-freerdp.sh          # 本机架构；或 build-freerdp.sh arm64
native/rdp/build.sh                  # 编 C ABI 封装 shim

# 构建 / 运行
dotnet build src/RemoteFlow.App.Mac
open src/RemoteFlow.App.Mac/bin/Debug/net10.0-macos/RemoteFlow.app
```

macOS 数据目录：`~/Library/Application Support/RemoteFlow/`（Secret 存于 Keychain）。

---

## 常见问题

**多显示器下，远程会话里鼠标移到某一侧边缘或角落时指针「跳帧」**

多发生在 RemoteFlow 窗口最大化、而且这一侧边缘正好贴着两块显示器交界的时候（例如会话在右边显示器上，左边缘和左下角会跳）；
窗口还原或缩小、不贴交界时就不会出现，与远端系统、网络无关。原因是 Windows 11 在显示器交界处会吸附、跳转光标。
关闭 **设置 → 系统 → 屏幕 → 多显示器 →「在显示器之间轻松移动光标」** 即可。

**RDP 连接一直白屏、过一会提示「两台计算机无法在分配的时间内连接」**

多见于域控制器、带「登录消息」对话框等登录较慢的服务器。到 **设置 → RDP → 连接 →「连接超时（秒）」** 调大（默认 120，与 mstsc 一致，范围 10–600）。
仍有问题时，把 **设置 → 数据与备份 →「日志级别」** 切到「调试」后再连一次，日志在数据目录的 `logs` 文件夹（不含密码），反馈时附上。

**主机列表里的列宽不合适 / 想恢复默认**

拖动列头右缘的分隔线调整，双击分隔线恢复该列的默认宽度。窗口较窄时，次要列（标签、分组、最近连接、协议、主机）会按优先级自动收起，把某一列拖得越宽，越早收起后面的列；
把窗口拉宽即可重新显示。

**在 SSH 会话里运行 Claude Code，没有收到“需要确认”的提醒**

Claude Code 在它不认识的终端里默认不发任何提醒。在**运行 Claude Code 的那台计算机上**把通知方式设为响铃：
在 `~/.claude/settings.json`（Windows 为 `%USERPROFILE%\.claude\settings.json`）中加入 `"preferredNotifChannel": "terminal_bell"`。
Codex 在 `~/.codex/config.toml` 的 `[tui]` 小节中开启通知，具体键名以所装版本的官方文档为准。

**程序突然退出，想留下现场以便排查**

程序自身代码出错时会自动把转储写到数据目录的 `crash-dumps` 文件夹（保留最近 3 份）。
远程桌面控件、终端组件等原生代码直接结束进程时程序来不及处理，需要借助 Windows 错误报告。以管理员身份在 PowerShell 中运行：

```powershell
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps'
New-Item $key -Force | Out-Null
Set-ItemProperty $key DumpFolder "$env:LOCALAPPDATA\CrashDumps" -Type ExpandString
Set-ItemProperty $key DumpCount 3 -Type DWord
Set-ItemProperty $key DumpType 1 -Type DWord   # 1 = 小型转储
```

此设置对本机所有应用程序生效。问题复现并取得 `%LOCALAPPDATA%\CrashDumps` 中的转储后，若该注册表项是这次新建的，可用 `Remove-Item $key` 删除；原本就有的，只恢复改动过的值。

**外部计算机连不上反向隧道发布的服务**

按顺序排查：① 在“反向隧道”页点“检查状态”，看端口是否在中转服务器上监听，未监听时看附带的服务日志；
② 外部连接的主机必须填 `127.0.0.1`（不是中转服务器的地址），端口是“中转端口”，并把中转服务器设为跳转主机；
③ 本机服务显示“等待重试”时多半是到中转服务器的 SSH 连不上或端口被占用，日志里有原因；
④ 改过隧道设置或更新过 RemoteFlow 后，需要点“重新安装”。

**想让中转服务器只允许密钥登录，在 RemoteFlow 里怎么用密钥**

1. 在你的计算机生成密钥并把公钥放到服务器：`ssh-keygen -t ed25519`，再把公钥内容追加到服务器账号的 `~/.ssh/authorized_keys`（每行一把；多台客户端各用自己的密钥，各占一行）。
2. 先用密钥登录成功，**保持一个已登录的窗口**，再在服务器上新建 `/etc/ssh/sshd_config.d/01-keyonly.conf`，写入 `PasswordAuthentication no`、`KbdInteractiveAuthentication no`、`PermitRootLogin prohibit-password`，执行 `sudo sshd -t && sudo systemctl reload ssh`。文件名用 `01-` 开头，免得被云镜像自带的 `50-cloud-init.conf` 覆盖。
3. 在 RemoteFlow 的“凭据”页新建类型为“SSH 私钥”的凭据，粘贴**私钥**（没有 `.pub` 后缀的那个文件）全文；有口令的把口令填进密码栏。再把中转服务器那条 SSH 连接的凭据换成它。反向隧道的安装也可以用这条私钥凭据。
4. 验证：`ssh -o PubkeyAuthentication=no 用户名@服务器` 应直接提示 `Permission denied (publickey)`。

**在 Windows Server 上 SSH 终端提示“未安装 WebView2 运行时”**

Windows Server 通常不自带 WebView2 运行时，装[常青版独立安装程序（x64）](https://developer.microsoft.com/microsoft-edge/webview2/)后重新打开即可；RDP、VNC 与反向隧道不依赖它。

**在 Windows Server 2012 R2 等较老系统上启动报「丢失 `api-ms-win-crt-*.dll`」**

系统缺少通用 C 运行库，见 [系统要求](#系统要求) 中「在较老的 Windows 上运行」一节。

---

## 反馈与贡献

- 遇到问题或有想法：到 [Issues](https://github.com/enpiaohj/remoteflow/issues) 提出，
  请附上版本号（「设置 → 关于」可见）、操作步骤和相关日志（`logs/` 下的日志不含 Secret，
  但分享前仍建议检查主机名等信息）。
- 提交代码前请先开 Issue 说明改动方向。约定：UI 层保持极薄、逻辑下沉 ViewModel；
  改动共享层（`Core` / `Presentation`）会同时影响两个平台，优先只增不删；
  新增第三方依赖需同步更新 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- 安全问题请按 [SECURITY.md](SECURITY.md) 私下披露，不要公开提 Issue。

---

## License

本应用依据 **GPL-3.0** 许可证发布，不附带任何担保；随源码分发与运行时引用的
第三方组件及其许可证见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
