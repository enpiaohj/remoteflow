# RemoteFlow v0.54.0

发布日期：2026-12-31

面向 **跨平台独立加密文件传输与双栏工作台、剪贴板二进制流隔离、多显卡编码兼容及高速画面细节打磨（含 Mac 轻代理正式版 `v0.2.4`）** 的正式版：新增独立 P2P 端到端加密文件传输通道（`p2p-file`，支持大文件与文件夹递归、真断点续传与实时速率/ETA）；重构 Windows 独立文件传输 Tab 为双栏文件管理器（原生 Windows 外壳图标、双向拖拽、快捷目录、即时筛选与列头排序、按设备持久记住最后本地与远端位置）；剪贴板文件拆离独立二进制流防阻塞并补齐多厂商显卡硬编兼容与解码自愈；彻底根治高速连接静屏偶现 256×256 方块，并补齐云同步登录与解锁表单回车提交。同时同步发布 **macOS 桌面端正式版 `macos-v0.12.0`**（独立版本线，Build `38`，Apple Silicon `arm64` DMG）。

## Added
- **独立 P2P 端到端加密文件传输通道（`p2p-file`，Windows / Mac 双向互传 + Mac 轻代理 `v0.2.4`）**：
  - 新增 `P2pFileProtocol`、`P2pFileHostHandler`、`P2pFileSystem`、`P2pFileSystemFactory` 及 Mac 端 `MacP2pFileStreamHandler`，独立加密流与画面和剪贴板解耦，默认启用。
  - 支持 `IResumableRemoteFileSystem` 真断点续传（`probe_partial` 偏移探测与 `.rfpart` 续传写入）、实时传输速率 / 剩余时间（ETA）统计与单条目一键断点续传重试。
  - 全界面打通文件传输入口：列表行按钮、右键菜单、详情面板独立按钮、连接下拉菜单、会话工具栏与全屏悬浮药丸条均可一键直达。
- **Windows 专业双栏文件传输工作台与最后传输位置记忆**：
  - 新增 `DualPaneFileTransferView` 与 `LocalFileBrowserViewModel`：左栏「本机电脑」（磁盘根目录 / 面包屑 / 快捷目录 / 搜索 / 排序 / 新建、重命名与删除）↔ 右栏「远端主机」并排联动，支持双栏双向拖拽与资源管理器拖入上传；SSH 会话右侧栏继续保留紧凑单栏并支持拖入上传。
  - 升级 `ShellIconProvider` 通过 Win32 `SHGetFileInfo` / `SHGetStockIconInfo` 全量显示 100% 原生 Windows 外壳图标。
  - 传输队列抽屉展示汇总速率/ETA、单条目进度条、取消/重试及「在资源管理器中定位文件（`explorer /select`）」。
  - 新增按设备持久记住文件传输最后本地目录与远端目录（仅存本机 `settings.json`，不污染云同步；目录失效时自动静默回落默认位置）。
- **剪贴板独立二进制文件流与多显卡硬编兼容 / 解码兼容模式**：
  - 剪贴板文件传输拆离至独立二进制流（`winstream-file` / `macstream-file`），配齐防回环基线与完整性校验。
  - `MediaFoundationH264Encoder` 优化 NVIDIA / Intel QSV / AMD AMF 多厂商硬编排序与初始化顺序；设置页新增「高速画面解码兼容模式」（自动优先硬解 / 兼容模式 / 强制软解）与 WebGL2 上下文丢失自动自愈。

## Fixed
- **根治高速连接静屏偶现 256×256 方块与 2px 暗黑框线（Mac 轻代理 `v0.2.4` + Windows 被控端 + 双端 `player.js`）**：
  - 修复 `MacLosslessPatchEncoder` 与 `LosslessPatchEncoder` 将纯色/极平坦 UI 背景留白（终端、IDE、侧边栏空白区）误判跳过挖洞的问题：平坦度 `≥ 85%` 的纯色瓦片改走 `8 KB` 极轻上限补齐，同时继续过滤大体积噪点壁纸。
  - 移除 `player.js` 无损补丁 WebGL2 Shader 6px 阶梯暗化羽化，消除 8-bit 预乘舍入在深色界面产生的 2px 暗槽框线，并将单波原子提交超时由 `45ms` 放宽至 `180ms` 防止半波提前亮屏。
- **修复「设置 → 云同步」账号密码登录与保管库解锁表单回车无响应（Windows & macOS）**：
  - 邮箱框按回车时若密码为空自动聚焦密码框、已填则直接登录；密码框、主密码框与恢复密钥框按回车直接提交并自动防重复触发。

## Known Issues
- 部分旧款 GPU（如 GTX 1060 6G）作为控制端观看高分辨率 Mac 画面时帧率偏低问题仍在持续收集客户端日志定位中（可在设置中切换「高速画面解码兼容模式」临时规避）。
- 剪贴板直接复制文件当前仍限单批次最多 50 个常规文件、总计 ≤2 GB；大文件或整文件夹传输请优先使用新增的独立「文件传输」通道。

## Upgrade / Rollback
- **升级**：正常退出旧版后直接运行 `RemoteFlow-v0.54.0-win-x64.exe` 或通过应用内更新升级；Mac 被控端建议通过右键「维护 → 更新或重新部署代理…」、菜单栏「检查更新…」或运行 `RemoteFlow-MacAgent-v0.2.4.command` 原地升级至 `v0.2.4`（自动保留系统权限与 P2P 绑定）。
- **回退**：退出本版后运行保留的 `v0.53.4` EXE 即可（数据库与设置均向后兼容）；macOS 桌面端对应正式版见独立 Release `macos-v0.12.0`。

## Verification
- Build：`dotnet build RemoteFlow.slnx -c Release`（0 警告、0 错误）；`dotnet build src/RemoteFlow.App.Mac -c Release -r osx-arm64`（0 错误）；`swiftc -O` 编译 `RemoteFlowAgent` `v0.2.4`（0 错误）；`node --check player.js` & `decoder-worker.js` 通过。
- Tests：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1,081 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Mac` 10 通过。
- Artifacts：`RemoteFlow-v0.54.0-win-x64.exe`（PE32+ GUI x86-64）；`RemoteFlow-v0.54.0-win-x64.zip`（根目录仅含单一 EXE，应用内更新契约校验通过）；`RemoteFlow-MacAgent-v0.2.4.command`（已在本机实机原地升级至 `v0.2.4` 验证通过）。
- 未执行：`RemoteFlow.IntegrationTests.Windows`、Windows 本机启动冒烟走查（本次构建机为 macOS arm64；Windows 端完整业务路径已由用户在 `rc.1`–`rc.9` 实机验收确认）。

## Artifacts
- `RemoteFlow-v0.54.0-win-x64.exe` —— 222,049,708 bytes · SHA-256：`934D11AE35ACE1EB5C25289EDBC7270F50696D932F2FD21F179162E7C8AC7E8C`
- `RemoteFlow-v0.54.0-win-x64.zip` —— 93,859,088 bytes · SHA-256：`232F8FAE73891A3A280539E4F86E80DC43DA98912CD2D2521ABA967EE76C872C`
- `RemoteFlow-MacAgent-v0.2.4.command` —— 640,309 bytes · SHA-256：`E6C667365F304D33334B6C68D9BFA7B46EDE73585AA6207C1EF52FE6C9F25EA0`
- `RemoteFlow-v0.54.0-source.zip`（由 Tag `v0.54.0` 生成的白名单源码压缩包，上传至 GitHub Release）

## Git
- Tag：`v0.54.0`
