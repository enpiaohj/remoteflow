# RemoteFlow macOS v0.12.1

发布日期：2027-01-01 · 上一正式版本 `macos-v0.12.0`（Build `38`）

macOS 桌面端本次同时发布 **Apple Silicon (`arm64`)** 与 **Intel (`x64`)** 两个架构的安装包，同步接入跨平台远控分辨率适配与锁屏恢复优化、高分屏呈帧修复、剪贴板/顶部工具栏体验改进，以及 **Mac 轻代理正式版 `v0.2.11`**。

## 新增与改进
- **双架构正式发布**：同时提供 `arm64`（Apple Silicon）与 `x64`（Intel）两份 DMG 安装包。
- **跨平台远控分辨率适配与锁屏恢复**（同步 `32ec56b`）：
  - 自动适配在锁屏和安全桌面期间先调整视频尺寸，解锁后再申请桌面分辨率。
  - 更新 macOS 端 `MacStreamSessionView`、`WinStreamSessionView`、`RdpScreenView`、`UnifiedTopBar` 与 `SessionStatusOverlay`，改善切换与连接状态显示。
  - 完善 `decoder-worker.js`、`player.js` 高分屏呈帧与剪贴板同步（`ClipboardReader` / `StreamClipboardSyncTracker`）。
- **随版附带 Mac 轻代理正式版 `v0.2.11`（`RemoteFlow-MacAgent-v0.2.11.command`）**：
  - 同步 `v0.55.0` 的双端实时麦克风重定向后端支持（`MacVirtualMicSink`）与 `v0.55.1` 的远控分辨率适配及虚拟屏兼容性改进。

## 修复
- 修复 `macos-v0.12.0` 之后跨平台远控分辨率适配、锁屏恢复与高分屏呈帧问题（`32ec56b`）。
- 修复文件传输完成文案刷新后的状态发布问题（`e7ead79`）。
- 更新 `native/rdp/build-freerdp.sh`、`build.sh` 与 `remoteflow_rdp.c` 以改善跨架构打包与 RDP 兼容性。

## 升级与回退
- **升级**：按本机芯片选择 `RemoteFlow-v0.12.1-macos-arm64.dmg`（Apple Silicon）或 `RemoteFlow-v0.12.1-macos-x64.dmg`（Intel），挂载后将 `RemoteFlow.app` 拖入「应用程序」覆盖旧版即可。若本机或远端 Mac 充当被控端，可按需运行 `RemoteFlow-MacAgent-v0.2.11.command` 更新轻代理。
- **回退**：退出新版并重新安装保留的 `macos-v0.12.0` DMG 即可（数据与配置向后兼容）；轻代理如需回退，重新运行上一版 `.command` 部署脚本即可。

## 验证
- **源码一致性**：`RemoteFlow-macos-v0.12.1-source.zip` 与 `releases/macos-v0.12.1/source/` 逐文件核对一致，共 **938** 个文件，解压后单顶层目录 `RemoteFlow-macos-v0.12.1/`。
- **架构与签名**：
  - `RemoteFlow-v0.12.1-macos-x64.dmg`：主可执行文件与全部随包 Mach-O 架构校验为 `x86_64`；`codesign --verify --deep --strict` 通过（临时签名 ad-hoc）。
  - `RemoteFlow-v0.12.1-macos-arm64.dmg`：主可执行文件与全部随包 Mach-O 架构校验为 `arm64`；`codesign --verify --deep --strict` 通过（临时签名 ad-hoc）。
- **实机启动冒烟测试**：
  - Intel Mac（macOS 15.8.5，`x86_64`）：挂载 `x64` DMG，在隔离数据目录启动 `RemoteFlow.app` 后存活并正常退出（`exit=0`），SQLite 数据库正常创建。
  - Mac mini M6（macOS 27.3.1，`arm64`）：挂载 `arm64` DMG，在隔离数据目录启动 `RemoteFlow.app` 后存活并正常退出（`exit=0`），SQLite 数据库正常创建。
- **自动化测试**：
  - Intel Mac（`x86_64`）：`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests` 1,084 通过 / 5 跳过 / 0 失败（2 分 58 秒）；`RemoteFlow.IntegrationTests.Mac` 10 通过 / 0 失败。
  - Mac mini M6（`arm64`）：`RemoteFlow.Core.Tests` 217 通过 / 0 失败；`RemoteFlow.IntegrationTests.Mac` 10 通过 / 0 失败。
  - 未完成项：Mac mini M6 上的 `RemoteFlow.IntegrationTests` 曾出现长时间无输出挂起（已确认同一源码在 Intel Mac 全部通过）；未执行 Apple Developer ID 公证；未执行轻代理现场升级与双机锁屏全流程复测。

## 已知问题
- **未含 Developer ID 公证**：构建机无 Developer ID Application 证书，本版两个 DMG 均使用项目支持的临时签名（ad-hoc），未经过 Apple 公证；首次打开时可能遇到系统安全提示，需右键「打开」或在「系统设置 → 隐私与安全性」中放行。
- **构建警告**：两架构编译日志中出现 `RemoteFlow.Presentation/Terminal/Assets/*` 的 `PublishFolderType` 元数据提示（未复制到应用捆绑包，与原工程配置一致）以及 `install_name_tool` 修改 dylib 导致重签名前的提示；最终 `codesign --verify --deep --strict` 均已通过。

## 产物
- `RemoteFlow-v0.12.1-macos-arm64.dmg` —— 61,262,554 bytes · SHA-256：`9231409F0DBFB954BFC120095AC6544677AB762CB23291C79A66A5F7C75493F5`
- `RemoteFlow-v0.12.1-macos-x64.dmg` —— 63,264,295 bytes · SHA-256：`2B2CD2AF7C8E61C4E1C2B4DFE460E2030E5844F1038E64B422DC7D079B557916`
- `RemoteFlow-MacAgent-v0.2.11.command` —— 680,942 bytes · SHA-256：`188F2955DA9FB4EDFA9CB4D2D3BA701BD62B4CE0BE881714D129167AABFE21B5`
- `RemoteFlow-macos-v0.12.1-source.zip` —— 9,709,008 bytes · SHA-256：`8FECE0A46937168F1495DFBFDB83DFC21A464FDEFE31D67724DDF9BF68ACF07C`

## Git
- Commit：`2a9412e`（源码基线）
- Tag：`macos-v0.12.1`
