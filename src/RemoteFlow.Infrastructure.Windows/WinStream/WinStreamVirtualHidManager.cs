using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 高速画面硬件级虚拟 HID 键鼠驱动管理器（对标网易 UU 远程 <c>UUYCInput Virtual HID</c>）：
/// • 内嵌 MIT 开源、经 EV 代码签名的 UMDF2 用户态虚拟 HID 驱动 <c>FakerInput v0.1.1</c>（34 KB，零蓝屏风险）；
/// • 由 <c>RemoteFlowHostService</c>（<c>LocalSystem</c>）静默注册 <c>root\FakerInput</c> 虚拟键鼠设备；
/// • 注入的键鼠事件经 Windows <c>hidclass.sys → kbdclass.sys / mouclass.sys</c> 进入内核输入队列，
///   不带用户态 <c>LLKHF_INJECTED</c> 标志，彻底解决《剑网3》等网游/DirectInput 屏蔽 <c>SendInput</c> 键盘的问题；
/// • 卸载后台支持服务时同步干净卸载虚拟 HID 设备与驱动文件。
/// </summary>
[SupportedOSPlatform("windows")]
public static class WinStreamVirtualHidManager
{
    public const string EmbeddedResourceName = "RemoteFlow.WinStream.FakerInputDriver.zip";
    public const string HardwareId = @"root\FakerInput";

    // System 设备类 GUID（与 FakerInput.inf 中 ClassGuid={4d36e97d-e325-11ce-bfc1-08002be10318} 一致）
    private static readonly Guid GuidDevClassSystem = new("4d36e97d-e325-11ce-bfc1-08002be10318");
    private const uint DigcfAllClasses = 0x00000004;
    private const uint DicdGenerateId = 0x00000001;
    private const uint SpdrpHardwareId = 0x00000001;
    private const uint DifRegisterDevice = 0x00000019;
    private const uint DifRemove = 0x00000005;
    private const uint InstallFlagForce = 0x00000001;

    private static readonly object OpLock = new();

    public static string DriverInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteFlow", "VirtualInput");

    /// <summary>检查嵌入的签名 FakerInput 驱动压缩包是否完整可用（单测/自检用）。</summary>
    public static bool HasEmbeddedDriverPayload()
    {
        using var stream = typeof(WinStreamVirtualHidManager).Assembly.GetManifestResourceStream(EmbeddedResourceName);
        return stream is { Length: > 10_000 };
    }

    /// <summary>检查本机是否已注册 <c>root\FakerInput</c> 设备节点。</summary>
    public static bool IsDriverDevicePresent() => FindFakerInputDevInsts().Count > 0;

    /// <summary>检查 <c>root\FakerInput</c> 是否已启用且无异常错误码。</summary>
    public static bool IsVirtualHidReady()
    {
        foreach (var devInst in FindFakerInputDevInsts())
        {
            if (CM_Get_DevNode_Status(out _, out var problem, devInst, 0) == 0 && problem == 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 静默安装（或校验）<c>FakerInput</c> 虚拟 HID 键鼠驱动（仅管理员 / <c>LocalSystem</c> 上下文调用）。
    /// 若本机已有健康实例则零改动秒返。
    /// </summary>
    public static bool EnsureInstalled(Action<string>? log = null)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            log?.Invoke($"虚拟 HID 键鼠驱动跳过：当前架构 {RuntimeInformation.ProcessArchitecture} 非 x64。");
            return false;
        }

        lock (OpLock)
        {
            try
            {
                if (IsVirtualHidReady())
                {
                    log?.Invoke("虚拟 HID 键鼠驱动 root\\FakerInput 已就绪。");
                    return true;
                }

                if (!ExtractDriverFiles(log, out var infPath, out var dllPath, out var catPath))
                    return false;

                ImportTrustedPublisherCerts(dllPath, catPath, log);

                if (!IsDriverDevicePresent())
                {
                    if (!CreateRootEnumeratedDevice(HardwareId, log))
                        return false;
                }

                if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, infPath, InstallFlagForce, out _))
                {
                    var err = Marshal.GetLastWin32Error();
                    log?.Invoke($"安装 FakerInput 虚拟 HID 驱动失败（UpdateDriverForPlugAndPlayDevicesW err={err}），保留 SendInput 回退。");
                    return false;
                }

                // 若设备处于禁用态则启用。
                foreach (var devInst in FindFakerInputDevInsts())
                {
                    CM_Enable_DevNode(devInst, 0);
                }

                log?.Invoke("已静默安装并启用 FakerInput 硬件级虚拟 HID 键鼠驱动（支持游戏 DirectInput / 反作弊场景）。");
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"安装虚拟 HID 键鼠驱动异常：{ex.Message}");
                return false;
            }
        }
    }

    /// <summary>彻底卸载虚拟 HID 键鼠设备与驱动文件（随卸载后台支持服务一键清理）。</summary>
    public static void Uninstall(Action<string>? log = null)
    {
        lock (OpLock)
        {
            try
            {
                RemoveAllFakerInputDevices(log);
                if (Directory.Exists(DriverInstallDir))
                {
                    try { Directory.Delete(DriverInstallDir, recursive: true); } catch { }
                }
                log?.Invoke("已卸载 RemoteFlow 虚拟 HID 键鼠驱动设备。");
            }
            catch (Exception ex)
            {
                log?.Invoke($"卸载虚拟 HID 键鼠驱动异常：{ex.Message}");
            }
        }
    }

    private static bool ExtractDriverFiles(Action<string>? log, out string infPath, out string dllPath, out string catPath)
    {
        infPath = string.Empty;
        dllPath = string.Empty;
        catPath = string.Empty;

        using var stream = typeof(WinStreamVirtualHidManager).Assembly.GetManifestResourceStream(EmbeddedResourceName);
        if (stream is null)
        {
            log?.Invoke($"缺少内嵌资源 {EmbeddedResourceName}。");
            return false;
        }

        Directory.CreateDirectory(DriverInstallDir);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var target = Path.Combine(DriverInstallDir, entry.Name);
            try
            {
                using var src = entry.Open();
                using var dst = File.Create(target);
                src.CopyTo(dst);
            }
            catch (IOException) when (File.Exists(target))
            {
                // 驱动文件被 WUDFHost 占用说明已就位。
            }
        }

        infPath = Path.Combine(DriverInstallDir, "FakerInput.inf");
        dllPath = Path.Combine(DriverInstallDir, "FakerInput.dll");
        catPath = Path.Combine(DriverInstallDir, "fakerinput.cat");
        if (!File.Exists(infPath) || !File.Exists(dllPath) || !File.Exists(catPath))
        {
            log?.Invoke("FakerInput 驱动文件解压不完整。");
            return false;
        }
        return true;
    }

    private static void ImportTrustedPublisherCerts(string dllPath, string catPath, Action<string>? log)
    {
        try
        {
            using var store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            foreach (var file in new[] { dllPath, catPath })
            {
                if (!File.Exists(file)) continue;
                using var cert = WinStreamVirtualDisplayManager.TryReadAuthenticodeCertificate(file);
                if (cert is null) continue;
                if (store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, validOnly: false).Count == 0)
                {
                    store.Add(cert);
                    log?.Invoke($"已导入 FakerInput 代码签名证书至 TrustedPublisher（{cert.Subject}）。");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"导入 FakerInput 签名证书跳过：{ex.Message}");
        }
    }

    private static bool CreateRootEnumeratedDevice(string hardwareId, Action<string>? log)
    {
        var classGuid = GuidDevClassSystem;
        var devInfoSet = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            log?.Invoke($"SetupDiCreateDeviceInfoList 失败（err={Marshal.GetLastWin32Error()}）。");
            return false;
        }

        try
        {
            var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfoW(devInfoSet, "System", ref classGuid, "FakerInput Device", IntPtr.Zero, DicdGenerateId, ref devInfoData))
            {
                log?.Invoke($"SetupDiCreateDeviceInfoW 失败（err={Marshal.GetLastWin32Error()}）。");
                return false;
            }

            var multiSz = hardwareId + "\0\0";
            var bytes = System.Text.Encoding.Unicode.GetBytes(multiSz);
            if (!SetupDiSetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, SpdrpHardwareId, bytes, (uint)bytes.Length))
            {
                log?.Invoke($"SetupDiSetDeviceRegistryPropertyW(HARDWAREID) 失败（err={Marshal.GetLastWin32Error()}）。");
                return false;
            }

            if (!SetupDiCallClassInstaller(DifRegisterDevice, devInfoSet, ref devInfoData))
            {
                log?.Invoke($"SetupDiCallClassInstaller(DIF_REGISTERDEVICE) 失败（err={Marshal.GetLastWin32Error()}）。");
                return false;
            }

            return true;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static void RemoveAllFakerInputDevices(Action<string>? log)
    {
        var devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DigcfAllClasses);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return;
        try
        {
            uint index = 0;
            while (true)
            {
                var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, index++, ref devInfoData)) break;
                if (!MatchesFakerInputHardwareId(devInfoSet, ref devInfoData)) continue;
                if (!SetupDiCallClassInstaller(DifRemove, devInfoSet, ref devInfoData))
                {
                    log?.Invoke($"移除 root\\FakerInput 设备失败（err={Marshal.GetLastWin32Error()}）。");
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static List<uint> FindFakerInputDevInsts()
    {
        var result = new List<uint>();
        var devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DigcfAllClasses);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return result;
        try
        {
            uint index = 0;
            while (true)
            {
                var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, index++, ref devInfoData)) break;
                if (MatchesFakerInputHardwareId(devInfoSet, ref devInfoData))
                    result.Add(devInfoData.DevInst);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
        return result;
    }

    private static bool MatchesFakerInputHardwareId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData)
    {
        var buf = new byte[512];
        if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, SpdrpHardwareId, out _, buf, (uint)buf.Length, out var reqSize) || reqSize < 4)
            return false;
        var text = System.Text.Encoding.Unicode.GetString(buf, 0, (int)Math.Min(reqSize, (uint)buf.Length));
        return text.Contains("FakerInput", StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr deviceInfoSet, string deviceName, ref Guid classGuid, string? deviceDescription,
        IntPtr hwndParent, uint creationFlags, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        byte[] propertyBuffer, uint propertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr hwndParent, string hardwareId, string fullInfPath, uint installFlags, out bool bRebootRequired);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Enable_DevNode(uint devInst, uint flags);
}
