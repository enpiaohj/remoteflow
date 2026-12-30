# FakerInput Virtual HID Driver (`win-x64`)

- **Upstream**: https://github.com/Ryochan7/FakerInput
- **Version**: `v0.1.1` (released 2025-12-19)
- **License**: MIT License (`Copyright (c) 2021 Travis Nickles`)
- **Architecture**: Microsoft UMDF2 User-Mode Virtual HID Minidriver (`root\FakerInput`, `VID=0xFE0F`, `PID=0x00FF`)
- **Code Signature**: EV Authenticode signed by `Ryodigi Solutions LLC` (`FakerInput.dll` + `fakerinput.cat`)
- **Payload**: `FakerInput-0.1.1-x64.zip` (`FakerInput.dll`, `fakerinput.cat`, `FakerInput.inf`), embedded into `RemoteFlow.Infrastructure.Windows.dll` as `RemoteFlow.WinStream.FakerInputDriver.zip` with compile-time SHA-256 verification.
- **Purpose**: Provides authentic hardware-level HID keyboard & relative mouse injection for `RemoteFlowHostService` so DirectInput / game clients that reject user-mode `SendInput` (`LLKHF_INJECTED`) receive full keyboard and 3D mouse support, matching NetEase UU Remote (`UUYCInput Virtual HID`) without kernel-mode BSOD risk.
