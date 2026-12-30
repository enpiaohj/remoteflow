# turbojpeg（VNC Tight 编码的 JPEG 解码）

`Community.MarcusW.VncClient` 运行时按名称 `turbojpeg` 加载 libjpeg-turbo 的 TurboJPEG API；
找不到时 VNC 不支持 Tight 编码（日志警告「The TurboJPEG library is not installed」），画质相同但带宽与 CPU 更高。

本目录的 DLL 原样取自 libjpeg-turbo 官方发布，未做任何修改，随 Windows 程序打包（见 `src/RemoteFlow.App/RemoteFlow.App.csproj`）。

| 项 | 值 |
| --- | --- |
| 版本 | 3.2.1（2026-10-27 发布） |
| 来源 | https://github.com/libjpeg-turbo/libjpeg-turbo/releases/tag/3.2.1 |
| 安装包 | `libjpeg-turbo-3.2.1-vc-x64.exe`，SHA-256 `1F05BC3ED1585E6B12A8B0C24C8C5F07B1F6D90D01B4B709B331BEDC9D6E5838`（与 GitHub 发布页的 digest 一致；Authenticode 签名有效，签名者 Darrell Commander，即项目维护者） |
| 取出的文件 | 安装包内 `bin/turbojpeg.dll` |
| `win-x64/turbojpeg.dll` | 1,248,256 bytes，SHA-256 `3DD7A8A99DD744B4F53D8C8108CCA703ABE25C99CC526FC6BFC49CE681F975FD`；只依赖 `KERNEL32.dll`（静态链接 C 运行库） |
| 许可证 | IJG License + Modified (3-clause) BSD License，全文见同目录 `LICENSE.md`、`README.ijg` |

升级时：下载新版官方安装包 → 核对发布页 digest 与签名 → 用 7-Zip 解出 `bin/turbojpeg.dll` 替换 → 更新本表与 `THIRD-PARTY-NOTICES.md`。
