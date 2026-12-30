# RemoteFlow macOS v0.12.0

发布日期：2026-12-31 · 上一正式版本 `macos-v0.11.1`（Build `38`）

macOS 桌面端（Apple Silicon `arm64`）同步接入独立 P2P 加密文件传输通道（`p2p-file`）、真断点续传与全界面文件传输入口，新增按设备记住文件传输最后本地与远端目录、独立剪贴板二进制文件流与防回环机制、云同步登录/解锁表单回车提交，彻底根治高速连接静屏偶现 256×256 方块，并随版附带 **Mac 轻代理正式版 `v0.2.4`**。

## 新增
- **独立 P2P 端到端加密文件传输通道（`p2p-file`）与全界面入口**：
  - 支持与 Windows / macOS 托管设备通过独立加密流高速直连互传大文件与文件夹，支持真断点续传（`probe_partial` / `.rfpart`）、实时传输速率 / ETA 显示与失败重试。
  - 在列表行图标、右键菜单、右侧详情面板、统一顶栏全面开放独立文件传输入口，同一主机自动复用已有传输标签页。
- **文件传输记住最后传输位置**：
  - 按设备持久记忆最后使用的远端与本地目录（存本机 `settings.json`，不污染云同步），再次打开自动定位，原目录被删除时静默回落默认目录。
- **独立剪贴板二进制文件流与高速画面解码兼容模式**：
  - 剪贴板文件拆离至独立二进制流（`winstream-file` / `macstream-file`），同步加固跨会话防回环机制；设置页新增「高速画面解码兼容模式」。
- **随版附带 Mac 轻代理正式版 `v0.2.4`（`RemoteFlow-MacAgent-v0.2.4.command`）**：
  - 内置 `MacP2pFileStreamHandler` 独立 P2P 文件传输服务端（含 `probe_partial` 断点续传）及纯色 UI 留白无损补丁修复。

## 修复
- **根治高速连接静屏偶现 256×256 方块与 2px 暗黑框线**：
  - `MacLosslessPatchEncoder` / `LosslessPatchEncoder` 将纯色/极平坦 UI 背景（平坦度 `≥ 85%`）以 `8 KB` 极轻上限补齐，杜绝纯色终端/IDE 留白被挖洞；`player.js` 移除会制造 2px 暗槽框线的 6px 阶梯暗化羽化并将批次超时放宽至 `180ms`。
- **修复「设置 → 云同步」账号密码登录及保管库解锁表单回车无法提交**：
  - 在邮箱框、密码框、主密码框、恢复密钥框绑定 `insertNewline:` 回车响应，支持自动跳焦密码框与一键回车提交。

## 升级与回退
- **升级**：挂载 `RemoteFlow-v0.12.0-macos-arm64.dmg`，将 `RemoteFlow.app` 拖入「应用程序」覆盖旧版即可；若本机或远端 Mac 充当被控端，建议同步运行 `RemoteFlow-MacAgent-v0.2.4.command` 原地升级轻代理至 `v0.2.4`。
- **回退**：重新安装保留的 `macos-v0.11.1` DMG 即可（数据与配置均向后兼容）。

## 验证
- `dotnet build RemoteFlow.slnx -c Release`：0 警告、0 错误。
- `dotnet publish src/RemoteFlow.App.Mac -c Release -r osx-arm64`：0 错误；`scripts/bundle-freerdp.sh` 收齐 32 个 FreeRDP 依赖 dylib；全部 Mach-O 架构校验为 `arm64`。
- 签名校验：`codesign --verify --deep --strict` 通过（`RemoteFlow Local CodeSign` 持久化本地签名）。
- 实机验证：挂载 `RemoteFlow-v0.12.0-macos-arm64.dmg`，在隔离数据目录启动 `RemoteFlow.app` 存活 6 秒无崩溃，干净退出；本机 `/Applications/RemoteFlowAgent.app` 通过 `RemoteFlow-MacAgent-v0.2.4.command` 原地升级至 `v0.2.4` 并正常运行。
- 自动化测试：`RemoteFlow.Core.Tests` 201 通过；`RemoteFlow.IntegrationTests` 1,081 通过 / 5 跳过 / 0 失败；`RemoteFlow.IntegrationTests.Mac` 10 通过。
- 未执行：Intel `x64` DMG 构建与实机验证（本机为 Apple Silicon arm64，未安装 x64 OpenSSL/FreeRDP 交叉依赖）、`RemoteFlow.IntegrationTests.Windows`。

## 已知问题
- **未含 Developer ID 公证与 `x64` DMG**：本版 DMG 使用本地持久化自签证书（非 Apple Developer ID 公证），其他 Mac 首次打开需右键「打开」或在「系统设置 → 隐私与安全性」放行；本版仅包含 `arm64`（Apple Silicon）DMG，未包含 Intel `x64` DMG。
- 剪贴板直接复制文件当前支持单批次最多 50 个常规文件、总计 ≤2 GB；大文件或整文件夹传输请优先使用独立「文件传输」通道。

## 产物
- `RemoteFlow-v0.12.0-macos-arm64.dmg` —— 74.5 MB（78,110,459 bytes）· SHA-256：`FA4107A08DFE74807CC35DFCBAAE62C5CF65D273AEE59F40F612ADCDEAB5FC55`
- `RemoteFlow-MacAgent-v0.2.4.command` —— 640,309 bytes · SHA-256：`E6C667365F304D33334B6C68D9BFA7B46EDE73585AA6207C1EF52FE6C9F25EA0`
- `RemoteFlow-macos-v0.12.0-source.zip`（由 Tag `macos-v0.12.0` 生成的白名单源码压缩包，上传至 GitHub Release）

## Git
- Tag：`macos-v0.12.0`
