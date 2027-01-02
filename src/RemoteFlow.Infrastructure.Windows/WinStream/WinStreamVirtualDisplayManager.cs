using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// Windows 高速画面按需虚拟显示器管理器（对标网易 UU 远程 GameViewer / Apollo SudoVDA）：
/// • 内嵌 MIT 开源、经 SignPath Foundation 正式签名的 Microsoft IddCx（UMDF2 用户态）虚拟显示驱动 <c>MttVDD</c>（185 KB）；
/// • 平时保持设备禁用（零幽灵副屏、零 GPU/内存占用，不干扰本机日常使用）；
/// • 仅当远控端接入且检测到合盖/物理屏熄屏（DXGI 0 帧停滞）时，由 <c>LocalSystem</c> 服务秒级启用虚拟屏并切换为虚拟屏输出，
///   让 Windows DWM 在独显/核显上满速 60 FPS 渲染完整桌面（壁纸、Win11 任务栏、所有应用与游戏），直接走零拷贝 DXGI GPU → NVENC；
/// • 会话断开、管道异常或服务退出时自动禁用虚拟屏，100% 恢复物理屏幕，不遗留任何残影副屏。
/// </summary>
[SupportedOSPlatform("windows")]
public static class WinStreamVirtualDisplayManager
{
    public const string EmbeddedResourceName = "RemoteFlow.WinStream.VirtualDisplayDriver.zip";
    public const string HardwareId = @"Root\MttVDD";
    private const string MttVddPipeName = "MTTVirtualDisplayPipe";

    private static readonly Guid GuidDevClassDisplay = new("4d36e968-e325-11ce-bfc1-08002be10318");
    /// <summary>Windows 内核电源设置 GUID：笔记本合盖/开盖状态（0 = 合盖，1 = 开盖）。</summary>
    public static readonly Guid GuidLidSwitchStateChange = new("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3");
    private const uint DigcfAllClasses = 0x00000004;
    private const uint DicdGenerateId = 0x00000001;
    private const uint SpdrpHardwareId = 0x00000001;
    private const uint DifRegisterDevice = 0x00000019;
    private const uint DifRemove = 0x00000005;
    private const uint InstallFlagForce = 0x00000001;
    private const uint CmDisableUiNotOk = 0x00000004;
    private const uint SdcApply = 0x00000080;
    private const uint SdcTopologyExternal = 0x00000004;
    private const uint SdcTopologyExtend = 0x00000008;
    private const uint SdcTopologyClone = 0x00000002;
    private const uint SdcTopologyInternal = 0x00000001;
    private const uint WmPowerBroadcast = 0x0218;
    private const long PbtPowerSettingChange = 0x8013;
    private const uint DmPelsWidth = 0x00080000;
    private const uint DmPelsHeight = 0x00100000;
    private const uint DmDisplayFrequency = 0x00400000;
    private const uint CdsUpdateRegistry = 0x00000001;
    private const uint CdsGlobal = 0x00000008;
    private const int EnumCurrentSettings = -1;

    private static readonly object OpLock = new();
    private static readonly List<(int W, int H)> RecentCustomResolutions = [];
    private static SavedPhysicalDisplayMode? _savedPhysicalMode;
    private static SavedDisplayDpiState? _savedDisplayDpi;

    private static readonly int[] StandardDpiPercents = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    private readonly record struct SavedPhysicalDisplayMode(
        string DeviceName,
        uint Width,
        uint Height,
        uint Frequency,
        uint BitsPerPel);

    private readonly record struct SavedDisplayDpiState(
        string DeviceName,
        LUID AdapterId,
        uint SourceId,
        int OriginalScaleRel);

    public static string DriverInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteFlow", "VirtualDisplay");

    public static string VddSettingsDir => @"C:\VirtualDisplayDriver";

    public static string VddSettingsPath => Path.Combine(VddSettingsDir, "vdd_settings.xml");

    /// <summary>检查嵌入的签名驱动压缩包是否完整可用（单测/自检用）。</summary>
    public static bool HasEmbeddedDriverPayload()
    {
        using var stream = typeof(WinStreamVirtualDisplayManager).Assembly.GetManifestResourceStream(EmbeddedResourceName);
        return stream is { Length: > 10_000 };
    }

    /// <summary>检查本机是否已注册 <c>Root\MttVDD</c> 虚拟显示适配器。</summary>
    public static bool IsDriverDevicePresent()
        => FindMttVddDevInsts().Count > 0;

    /// <summary>检查 <c>Root\MttVDD</c> 当前是否处于已启用且正常运行的活动状态。</summary>
    public static bool IsVirtualDisplayEnabled()
    {
        foreach (var devInst in FindMttVddDevInsts())
        {
            if (CM_Get_DevNode_Status(out _, out var problem, devInst, 0) == 0 && problem == 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 静默安装（或校验）<c>MttVDD</c> 虚拟显示驱动并保持默认禁用（零幽灵副屏）。
    /// 仅在管理员 / <c>LocalSystem</c> 上下文中调用。
    /// </summary>
    public static bool EnsureInstalled(Action<string>? log = null)
    {
        // 当前仅嵌入 x64 驱动；非 x64 架构直接优雅跳过，保留 DWM 合成兜底。
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            log?.Invoke($"虚拟显示驱动跳过：当前架构 {RuntimeInformation.ProcessArchitecture} 非 x64。");
            return false;
        }

        lock (OpLock)
        {
            try
            {
                if (!ExtractDriverFiles(log, out var infPath, out var dllPath, out var catPath))
                    return false;

                WriteVddSettingsXml(1920, 1080);

                if (IsDriverDevicePresent())
                {
                    // Windows 10（Build < 22000，IddCx 1.5/1.6）上 MttVDD 26.x（IddCx 1.11）会静默初始化 0 台显示器。
                    // 若检测到本机 Windows 10 已安装了与内嵌稳定签名版（24.12.24）大小不同的 MttVDD.dll，自动强制替换。
                    var installedDll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\UMDF\MttVDD.dll");
                    if (Environment.OSVersion.Version.Build < 22000
                        && File.Exists(installedDll)
                        && File.Exists(dllPath)
                        && new FileInfo(installedDll).Length != new FileInfo(dllPath).Length)
                    {
                        log?.Invoke("检测到 Windows 10 已安装不兼容的 MttVDD 驱动版本，正在自动替换为兼容 Windows 10/11 的稳定签名版（24.12.24）…");
                        SetEnabledInternal(enabled: false, log);
                        ImportTrustedPublisherCerts(dllPath, catPath, log);
                        if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, infPath, InstallFlagForce, out _))
                        {
                            var err = Marshal.GetLastWin32Error();
                            log?.Invoke($"替换 Windows 10 兼容版 MttVDD 驱动失败（err={err}）。");
                            return false;
                        }
                        var lidAfterReplace = TryQueryCurrentLidState();
                        DeactivateAfterRemoteSession(lidAfterReplace, log);
                        log?.Invoke("已自动替换为 Windows 10/11 通用稳定签名版 MttVDD 虚拟显示驱动。");
                        return true;
                    }

                    log?.Invoke("虚拟显示驱动 Root\\MttVDD 已就绪。");
                    return true;
                }

                // 1. 将 SignPath Foundation 官方代码签名证书导入 LocalMachine\TrustedPublisher，避免 PnP 弹窗阻塞静默安装。
                ImportTrustedPublisherCerts(dllPath, catPath, log);

                // 2. 使用原生 SetupAPI 注册 Root\MttVDD 设备节点并绑定已签名的 MttVDD.inf（免外部 nefconw.exe）。
                if (!CreateRootEnumeratedDevice(HardwareId, log))
                    return false;

                if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, infPath, InstallFlagForce, out _))
                {
                    var err = Marshal.GetLastWin32Error();
                    log?.Invoke($"UpdateDriverForPlugAndPlayDevicesW 失败（err={err}），尝试清理残留节点。");
                    RemoveAllMttVddDevices(log);
                    return false;
                }

                // 3. 刚安装后仅在确认存在物理亮屏（未合盖）时才安全休眠虚拟屏，保持日常 0 幽灵副屏；
                // 若在合盖/无头状态下远程安装，严禁在无物理输出时强行禁用唯一显示适配器（防 Win32k/LSM 0xD0000001）。
                var lidState = TryQueryCurrentLidState();
                DeactivateAfterRemoteSession(lidState, log);
                log?.Invoke("已静默安装 MttVDD 虚拟显示驱动。");
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"安装虚拟显示驱动异常：{ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// 为当前合盖/无头远控会话激活虚拟显示器，并将 Windows 显示拓扑切换为虚拟屏输出，
    /// 让 DWM 与 DXGI Desktop Duplication 立即恢复 60 FPS 零拷贝硬件渲染与编码。
    /// </summary>
    public static bool ActivateForRemoteSession(int preferredWidth, int preferredHeight, Action<string>? log = null, int refreshHz = 60)
    {
        lock (OpLock)
        {
            try
            {
                if (!EnsureInstalled(log))
                    return false;

                var (targetW, targetH) = NormalizeTargetResolution(preferredWidth, preferredHeight);
                var targetHz = NormalizeRefreshHz(refreshHz);
                WriteVddSettingsXml(targetW, targetH);

                // 若虚拟屏已处于活动状态（例如刚在 Winlogon 锁屏激活并完成了解锁切换），直接适配分辨率无需重启设备。
                if (!IsVirtualDisplayEnabled())
                {
                    if (!SetEnabledInternal(enabled: true, log))
                    {
                        log?.Invoke("启用 Root\\MttVDD 虚拟显示适配器失败。");
                        return false;
                    }
                }

                // 等待 Windows WDDM/IddCx 枚举出虚拟显示器（通常 300~900ms，最长等 3.5s）。
                // 关键：在曾执行过「仅物理屏」或外接物理屏的台式机上，重新启用 MttVDD 后 Windows CCD 会记住旧拓扑，
                // 导致 MttVDD 虽已就绪（EnumDisplayDevices 可见、targetAvailable=1），但 DISPLAY_DEVICE_ATTACHED_TO_DESKTOP=0。
                // 若只傻等 ATTACHED_TO_DESKTOP，3.5s 后必超时回退！因此一旦检测到未附加的 MttVDD 设备，
                // 立即通过 CCD QDC_ALL_PATHS 将该 MttVDD 路径激活为独占主屏（失败再退回 SDC_TOPOLOGY_EXTEND 附加）。
                var sw = Stopwatch.StartNew();
                var virtualDeviceName = string.Empty;
                var topologyAlreadySwitched = false;
                var attachAttempted = false;
                while (sw.ElapsedMilliseconds < 3500)
                {
                    if (TryFindActiveVirtualDisplayDevice(out virtualDeviceName))
                        break;
                    if (!attachAttempted && TryFindAnyVirtualDisplayDevice(out var unattachedDev))
                    {
                        attachAttempted = true;
                        log?.Invoke($"检测到虚拟显示适配器 {unattachedDev} 已上线但未附加到桌面，正在通过 CCD 激活虚拟屏路径…");
                        if (TrySwitchTopologyToVirtualDisplayOnly(unattachedDev, log))
                        {
                            topologyAlreadySwitched = true;
                        }
                        else
                        {
                            var extRc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcApply | SdcTopologyExtend);
                            log?.Invoke($"已回退调用 SetDisplayConfig(EXTEND) 附加虚拟显示器（rc={extRc}）。");
                        }
                        Thread.Sleep(300);
                        if (TryFindActiveVirtualDisplayDevice(out virtualDeviceName))
                            break;
                    }
                    Thread.Sleep(150);
                }

                if (string.IsNullOrEmpty(virtualDeviceName))
                {
                    log?.Invoke($"已启用虚拟显示适配器，但 3.5s 内未检测到活动虚拟输出（{DescribeDisplayDevicesForLog()}），自动禁用回退。");
                    SetEnabledInternal(enabled: false, log);
                    return false;
                }

                // 关键：无论笔记本合盖（内置屏占主屏）还是台式机外接物理屏（HDMI/DP），
                // 若存在多个活动输出，必须精确切换到「仅 MttVDD 虚拟显示器」单屏拓扑：
                // 1) 绝不使用模糊的 SDC_TOPOLOGY_EXTERNAL（台式机外接 HDMI/DP 时会反把虚拟屏顶掉！）
                // 2) 绝不回退 SDC_TOPOLOGY_CLONE（克隆模式会把虚拟屏分辨率锁死在物理屏原生分辨率如 2560×1440，导致自适应彻底失效！）
                // 使用 CCD SetDisplayConfig(SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES) 只保留 MttVDD 路径，
                // 在笔记本和台式机上都能确定性地把全部窗口与任务栏迁入虚拟屏，且支持任意自定义分辨率。
                var monitors = DxgiScreenCapture.EnumerateMonitors();
                if (!topologyAlreadySwitched && monitors.Count > 1)
                {
                    if (TrySwitchTopologyToVirtualDisplayOnly(virtualDeviceName, log))
                    {
                        Thread.Sleep(250);
                        if (TryFindActiveVirtualDisplayDevice(out var refreshedDev))
                            virtualDeviceName = refreshedDev;
                    }
                    else
                    {
                        log?.Invoke("未能切为虚拟屏独占拓扑，保持扩展模式直接调整虚拟显示器分辨率。");
                    }
                }

                // 将虚拟显示器实际 Windows 桌面分辨率与刷新率适配到主控端窗口/全屏尺寸（1:1 零滚条、支持 60/90/120/144Hz 高刷）。
                if (targetW > 0 && targetH > 0)
                {
                    RememberCustomResolution(targetW, targetH);
                    if (TryApplyDisplayResolution(virtualDeviceName, targetW, targetH, targetHz, log, logFailure: false))
                    {
                        // 给 DWM 200ms 完成新分辨率桌面首帧合成，减少主控端看到过渡黑帧的次数。
                        Thread.Sleep(200);
                    }
                    else if (TrySendVddPipeCommand("RELOAD_DRIVER", log))
                    {
                        // MttVDD 若此前已在运行（未经过重新 Enable），通过管道热重载 vdd_settings.xml 后再切换目标分辨率。
                        var reloadSw = Stopwatch.StartNew();
                        while (reloadSw.ElapsedMilliseconds < 2400)
                        {
                            Thread.Sleep(150);
                            if (!TryFindActiveVirtualDisplayDevice(out var reloadedDev)) continue;
                            virtualDeviceName = reloadedDev;
                            if (TryApplyDisplayResolution(virtualDeviceName, targetW, targetH, targetHz, log, logFailure: false))
                            {
                                Thread.Sleep(200);
                                break;
                            }
                        }
                    }
                }

                log?.Invoke($"虚拟显示器已激活（{virtualDeviceName}，目标 {targetW}×{targetH}@{targetHz}Hz，耗时 {sw.ElapsedMilliseconds}ms），DXGI 即将接管高刷零拷贝采集。");
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"激活虚拟显示器异常：{ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// 判定在给定合盖状态与物理显示拓扑检查结果下，是否允许安全禁用 <c>MttVDD</c> 虚拟显示适配器。
    /// 根治 Windows 本地会话管理器（LSM）Event ID 20 / <c>0xD0000001</c> 4 分钟登录死锁的核心安全不变量：
    /// 绝不在笔记本合盖（<paramref name="lidState"/> == 0）或无任何其他活动物理显示器时调用 <c>CM_Disable_DevNode</c>
    /// 抽走活动控制台会话的唯一显示输出。
    /// </summary>
    internal static bool ShouldAllowSafeDisable(int lidState, bool forceDisable, bool hasActiveNonVirtualDisplay)
    {
        if (forceDisable) return true;
        // 明确处于笔记本合盖状态：严禁禁用虚拟屏（待物理开盖收到 GUID_LIDSWITCH_STATE_CHANGE=1 后自动回收）。
        if (lidState == 0) return false;
        // 开盖笔记本或台式机：仍须先确认至少有一个非虚拟物理显示器处于桌面附加活动状态。
        return hasActiveNonVirtualDisplay;
    }

    /// <summary>检查当前系统是否至少存在一个非虚拟/非远控的物理显示器处于桌面附加活动状态。</summary>
    public static bool HasActiveNonVirtualDisplay()
    {
        for (uint i = 0; i < 128; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevicesW(null, i, ref dd, 0)) break;
            if ((dd.StateFlags & 1 /* DISPLAY_DEVICE_ATTACHED_TO_DESKTOP */) == 0) continue;
            if (IsVirtualDisplayDeviceString(dd.DeviceString)) continue;
            return true;
        }
        return false;
    }

    internal static bool IsVirtualDisplayDeviceString(string? deviceString)
    {
        if (string.IsNullOrWhiteSpace(deviceString)) return false;
        return deviceString.Contains("Virtual Display Driver", StringComparison.OrdinalIgnoreCase)
            || deviceString.Contains("MttVDD", StringComparison.OrdinalIgnoreCase)
            || deviceString.Contains("IddSampleDriver", StringComparison.OrdinalIgnoreCase)
            || deviceString.Contains("Remote Display", StringComparison.OrdinalIgnoreCase)
            || deviceString.Contains("GameViewer", StringComparison.OrdinalIgnoreCase)
            || deviceString.Contains("OrayIdd", StringComparison.OrdinalIgnoreCase)
            || deviceString.Contains("Parsec", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 安全休眠虚拟显示器（防 Win32k/LSM <c>0xD0000001</c> 死锁）：
    /// 1. 若笔记本仍处于合盖状态（<paramref name="lidState"/> == 0），保持虚拟屏在线以维持会话显示子系统健康，
    ///    同时让二次及后续远控秒开 60 FPS 零黑闪；待物理开盖后由电源事件自动回收；
    /// 2. 若已开盖或连接了物理外接屏，必须**先**通过 <c>SetDisplayConfig</c> 恢复物理显示拓扑并验证物理屏在线，
    ///    **最后**才执行 <c>CM_Disable_DevNode</c>，绝不允许先把唯一显卡输出抽空。
    /// </summary>
    public static bool DeactivateAfterRemoteSession(int lidState = -1, Action<string>? log = null, bool force = false)
    {
        lock (OpLock)
        {
            try
            {
                if (!IsDriverDevicePresent() || !IsVirtualDisplayEnabled())
                    return true;

                // 若调用方未传入合盖状态，尝试即时向内核电源管理器探测一次（耗时 < 5ms）。
                var effectiveLid = lidState >= 0 ? lidState : TryQueryCurrentLidState();
                if (!force && effectiveLid == 0)
                {
                    log?.Invoke("检测到笔记本仍处于合盖状态，保持虚拟显示器在线以防止 Win32k/LSM 失去显示输出（开盖后将自动休眠恢复物理屏）。");
                    return false;
                }

                // 关键顺序：先在虚拟屏仍在线时恢复物理屏拓扑，让 DWM 无缝迁移到物理显示器！
                // 优先尝试 SDC_TOPOLOGY_EXTEND（兼顾笔记本外接屏与多屏台式机，随后禁用虚拟屏即自然回到原有物理屏组合），
                // 若失败再回退 SDC_TOPOLOGY_INTERNAL。
                var rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcApply | SdcTopologyExtend);
                if (rc != 0)
                {
                    rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcApply | SdcTopologyInternal);
                }
                Thread.Sleep(300);

                var hasPhysical = HasActiveNonVirtualDisplay();
                if (!ShouldAllowSafeDisable(effectiveLid, force, hasPhysical))
                {
                    log?.Invoke($"未检测到活动物理显示器（lid={effectiveLid}, topologyRc={rc}），保持虚拟显示器在线以避免会话失去图形输出。");
                    return false;
                }

                SetEnabledInternal(enabled: false, log);
                log?.Invoke($"物理显示器已恢复在线（lid={effectiveLid}），已安全休眠虚拟显示器（零幽灵副屏）。");
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"关闭虚拟显示器异常：{ex.Message}");
                return false;
            }
        }
    }

    /// <summary>兼容旧签名：内部自动探测当前合盖与物理屏状态执行安全休眠。</summary>
    public static void DeactivateAfterRemoteSession(Action<string>? log)
        => DeactivateAfterRemoteSession(lidState: -1, log: log, force: false);

    /// <summary>
    /// 通过官方 Win32 <c>RegisterPowerSettingNotification(GUID_LIDSWITCH_STATE_CHANGE)</c> 瞬时探测本机合盖状态：
    /// 返回 <c>0</c>=合盖、<c>1</c>=开盖、<c>-1</c>=无合盖传感器（台式机）或不可探测。
    /// </summary>
    public static int TryQueryCurrentLidState()
    {
        try
        {
            int lid = -1;
            var guid = GuidLidSwitchStateChange;
            LidProbeWndProc proc = (hwnd, msg, wParam, lParam) =>
            {
                if (msg == WmPowerBroadcast && wParam.ToInt64() == PbtPowerSettingChange && lParam != IntPtr.Zero)
                {
                    if (TryParseLidPowerSetting(lParam, out var val))
                    {
                        lid = val;
                    }
                }
                return DefWindowProcW(hwnd, msg, wParam, lParam);
            };

            var clsName = $"RFLidProbe_{Environment.ProcessId}_{Environment.TickCount64}";
            var wc = new LID_WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<LID_WNDCLASSEXW>(),
                lpfnWndProc = proc,
                lpszClassName = clsName,
            };
            if (RegisterClassExW(ref wc) == 0) return -1;

            var hwnd = CreateWindowExW(0, clsName, string.Empty, 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                UnregisterClassW(clsName, IntPtr.Zero);
                return -1;
            }
            IntPtr hNotify = IntPtr.Zero;
            try
            {
                hNotify = RegisterPowerSettingNotification(hwnd, ref guid, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */);
                if (hNotify != IntPtr.Zero)
                {
                    for (int i = 0; i < 8 && lid == -1; i++)
                    {
                        while (PeekMessageW(out var m, hwnd, 0, 0, 1 /* PM_REMOVE */))
                        {
                            DispatchMessageW(ref m);
                        }
                        if (lid == -1) Thread.Sleep(10);
                    }
                }
            }
            finally
            {
                if (hNotify != IntPtr.Zero) UnregisterPowerSettingNotification(hNotify);
                DestroyWindow(hwnd);
                UnregisterClassW(clsName, IntPtr.Zero);
                GC.KeepAlive(proc);
            }
            return lid;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>解析 <c>WM_POWERBROADCAST / PBT_POWERSETTINGCHANGE</c> 中的 <c>POWERBROADCAST_SETTING</c> 结构。</summary>
    internal static bool TryParseLidPowerSetting(IntPtr lParam, out int lidState)
    {
        lidState = -1;
        if (lParam == IntPtr.Zero) return false;
        var pbs = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
        if (pbs.PowerSetting != GuidLidSwitchStateChange) return false;
        if (pbs.DataLength >= 4)
        {
            lidState = Marshal.ReadInt32(IntPtr.Add(lParam, 20));
            return true;
        }
        if (pbs.DataLength >= 1)
        {
            lidState = pbs.Data;
            return true;
        }
        return false;
    }

    /// <summary>彻底卸载虚拟显示设备与驱动文件（随「卸载锁屏支持服务」一键清理）。</summary>
    public static void Uninstall(Action<string>? log = null)
    {
        lock (OpLock)
        {
            try
            {
                RemoveAllMttVddDevices(log);
                if (Directory.Exists(DriverInstallDir))
                {
                    try { Directory.Delete(DriverInstallDir, recursive: true); } catch { }
                }
                log?.Invoke("已卸载 RemoteFlow 虚拟显示驱动设备。");
            }
            catch (Exception ex)
            {
                log?.Invoke($"卸载虚拟显示驱动异常：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 在虚拟显示器已激活时，动态把虚拟屏分辨率自适应匹配到主控端最新窗口/全屏尺寸（对标 RDP 动态分辨率，零黑边）：
    /// 1. 若目标尺寸已在驱动模式表中，直接 <c>ChangeDisplaySettingsExW</c>（&lt;50ms 无感切换）；
    /// 2. 若为用户拖拽产生的全新自定义尺寸（返回 <c>DISP_CHANGE_BADMODE</c>），热写 <c>vdd_settings.xml</c> 并经
    ///    <c>\\.\pipe\MTTVirtualDisplayPipe</c> 发送 <c>RELOAD_DRIVER</c> 让 IddCx 驱动原地重载模式表（不禁用 PnP 设备，零 LSM 风险），
    ///    随后应用新分辨率，使「等比适应」与「1:1 原始」均满屏无黑边。
    /// </summary>
    public static bool TryResizeActiveVirtualDisplay(int width, int height, Action<string>? log = null, int refreshHz = 60)
    {
        lock (OpLock)
        {
            if (!IsVirtualDisplayEnabled() || !TryFindActiveVirtualDisplayDevice(out var devName))
                return false;

            var (targetW, targetH) = NormalizeTargetResolution(width, height);
            var targetHz = NormalizeRefreshHz(refreshHz);
            RememberCustomResolution(targetW, targetH);

            // 快速路径：模式已存在（含当前宽高已匹配且驱动不支持更高刷新率的无损短路）时直接返回，避免无意义重载或重复闪屏。
            if (TryApplyDisplayResolution(devName, targetW, targetH, targetHz, log, logFailure: false, out var appliedChanged))
            {
                if (appliedChanged) Thread.Sleep(150);
                return true;
            }

            // 动态自定义分辨率路径：更新 vdd_settings.xml 并通知 MttVDD 管道热重载模式表（绝不调用 CM_Disable_DevNode）。
            WriteVddSettingsXml(targetW, targetH);
            if (!TrySendVddPipeCommand("RELOAD_DRIVER", log))
            {
                log?.Invoke($"虚拟显示器不支持自定义分辨率 {targetW}×{targetH}@{targetHz}Hz 且驱动管道不可达（保留当前模式）。");
                return false;
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2400)
            {
                Thread.Sleep(150);
                if (!TryFindActiveVirtualDisplayDevice(out var refreshedDev))
                    continue;
                if (TryApplyDisplayResolution(refreshedDev, targetW, targetH, targetHz, log, logFailure: false))
                {
                    Thread.Sleep(180);
                    log?.Invoke($"已通过驱动热重载将虚拟显示器 {refreshedDev} 动态自适应为 {targetW}×{targetH}@{targetHz}Hz（耗时 {sw.ElapsedMilliseconds}ms）。");
                    return true;
                }
            }

            log?.Invoke($"虚拟显示器热重载后未能切换到 {targetW}×{targetH}@{targetHz}Hz（耗时 {sw.ElapsedMilliseconds}ms）。");
            return false;
        }
    }

    internal static int NormalizeRefreshHz(int refreshHz) => refreshHz switch
    {
        >= 140 => 144,
        >= 115 => 120,
        >= 85 => 90,
        _ => 60,
    };

    internal static (int Width, int Height) NormalizeTargetResolution(int preferredWidth, int preferredHeight)
    {
        if (preferredWidth < 800 || preferredHeight < 480)
            return (1920, 1080);
        var w = Math.Clamp(preferredWidth & ~1, 800, 3840);
        var h = Math.Clamp(preferredHeight & ~1, 480, 2160);
        return (w, h);
    }

    private static void RememberCustomResolution(int w, int h)
    {
        RecentCustomResolutions.RemoveAll(x => x.W == w && x.H == h);
        RecentCustomResolutions.Insert(0, (w, h));
        if (RecentCustomResolutions.Count > 4)
            RecentCustomResolutions.RemoveRange(4, RecentCustomResolutions.Count - 4);
    }

    /// <summary>向运行中的 <c>MttVDD</c> 命名管道发送 UTF-16LE 控制指令（如 <c>RELOAD_DRIVER</c>）。</summary>
    private static bool TrySendVddPipeCommand(string command, Action<string>? log)
    {
        try
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", MttVddPipeName, System.IO.Pipes.PipeDirection.InOut);
            pipe.Connect(timeout: 500);
            var payload = Encoding.Unicode.GetBytes(command);
            pipe.Write(payload, 0, payload.Length);
            pipe.Flush();
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"通知 MttVDD 管道指令 {command} 失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>生成标准 <c>vdd_settings.xml</c>（把主控端适配分辨率置顶，同时保留最近窗口尺寸与 1080p/1440p/1600p/4K 常用模式）。</summary>
    internal static string BuildVddSettingsXml(int preferredWidth, int preferredHeight)
    {
        var list = new List<(int W, int H)>
        {
            (1920, 1080),
            (1920, 1200),
            (2560, 1440),
            (2560, 1600),
            (3840, 2160),
        };

        // 保留最近使用过的自定义窗口尺寸，方便窗口 ↔ 全屏秒切免重载。
        for (int i = RecentCustomResolutions.Count - 1; i >= 0; i--)
        {
            var r = RecentCustomResolutions[i];
            list.RemoveAll(x => x.W == r.W && x.H == r.H);
            list.Insert(0, r);
        }

        var (pw, ph) = NormalizeTargetResolution(preferredWidth, preferredHeight);
        list.RemoveAll(x => x.W == pw && x.H == ph);
        list.Insert(0, (pw, ph));

        var sb = new StringBuilder(1024);
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<vdd_settings>");
        sb.AppendLine("  <monitors><count>1</count></monitors>");
        sb.AppendLine("  <gpu><friendlyname>default</friendlyname></gpu>");
        sb.AppendLine("  <global>");
        sb.AppendLine("    <g_refresh_rate>60</g_refresh_rate>");
        sb.AppendLine("    <g_refresh_rate>90</g_refresh_rate>");
        sb.AppendLine("    <g_refresh_rate>120</g_refresh_rate>");
        sb.AppendLine("    <g_refresh_rate>144</g_refresh_rate>");
        sb.AppendLine("    <g_refresh_rate>165</g_refresh_rate>");
        sb.AppendLine("  </global>");
        sb.AppendLine("  <resolutions>");
        foreach (var (w, h) in list)
        {
            sb.AppendLine($"    <resolution><width>{w}</width><height>{h}</height><refresh_rate>60</refresh_rate></resolution>");
        }
        sb.AppendLine("  </resolutions>");
        sb.AppendLine("  <options>");
        sb.AppendLine("    <CustomEdid>false</CustomEdid>");
        sb.AppendLine("    <PreventSpoof>false</PreventSpoof>");
        sb.AppendLine("    <EdidCeaOverride>false</EdidCeaOverride>");
        sb.AppendLine("    <HardwareCursor>true</HardwareCursor>");
        sb.AppendLine("    <SDR10bit>false</SDR10bit>");
        sb.AppendLine("    <HDRPlus>false</HDRPlus>");
        sb.AppendLine("    <logging>false</logging>");
        sb.AppendLine("    <debuglogging>false</debuglogging>");
        sb.AppendLine("  </options>");
        sb.AppendLine("  <logging><SendLogsThroughPipe>false</SendLogsThroughPipe><logging>false</logging><debuglogging>false</debuglogging></logging>");
        sb.AppendLine("  <colour><SDR10bit>false</SDR10bit><HDRPlus>false</HDRPlus><ColourFormat>RGB</ColourFormat></colour>");
        sb.AppendLine("  <cursor><HardwareCursor>true</HardwareCursor><CursorMaxX>128</CursorMaxX><CursorMaxY>128</CursorMaxY><AlphaCursorSupport>true</AlphaCursorSupport></cursor>");
        sb.AppendLine("</vdd_settings>");
        return sb.ToString();
    }

    private static void WriteVddSettingsXml(int preferredWidth, int preferredHeight)
    {
        Directory.CreateDirectory(VddSettingsDir);
        var xml = BuildVddSettingsXml(preferredWidth, preferredHeight);
        File.WriteAllText(VddSettingsPath, xml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static bool ExtractDriverFiles(Action<string>? log, out string infPath, out string dllPath, out string catPath)
    {
        infPath = Path.Combine(DriverInstallDir, "MttVDD.inf");
        catPath = Path.Combine(DriverInstallDir, "MttVDD.cat");
        dllPath = Path.Combine(DriverInstallDir, "MttVDD.dll");

        using var resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedResourceName);
        if (resStream is null)
        {
            log?.Invoke($"未找到内嵌虚拟显示驱动资源 {EmbeddedResourceName}。");
            return false;
        }

        Directory.CreateDirectory(DriverInstallDir);
        using var archive = new ZipArchive(resStream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            var fileName = Path.GetFileName(entry.FullName);
            if (string.IsNullOrWhiteSpace(fileName)) continue;
            if (!fileName.Equals("MttVDD.inf", StringComparison.OrdinalIgnoreCase)
                && !fileName.Equals("MttVDD.dll", StringComparison.OrdinalIgnoreCase)
                && !fileName.Equals("MttVDD.cat", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var dst = Path.Combine(DriverInstallDir, fileName);
            try
            {
                entry.ExtractToFile(dst, overwrite: true);
            }
            catch when (File.Exists(dst))
            {
                // 驱动已加载时 MttVDD.dll 可能被 WUDFHost 占用：文件已存在则跳过覆盖。
            }
        }

        return File.Exists(infPath) && File.Exists(catPath) && File.Exists(dllPath);
    }

    /// <summary>从已签名驱动文件提取代码签名证书（优先读取 PE 签名 MttVDD.dll，回退目录文件 MttVDD.cat）。</summary>
    internal static X509Certificate2? TryReadAuthenticodeCertificate(string primaryPath, string? fallbackPath = null)
    {
        foreach (var path in new[] { primaryPath, fallbackPath })
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try
            {
#pragma warning disable SYSLIB0057 // .NET 10 X509CertificateLoader 尚未提供 Authenticode PE/CAT 签名读取替代 API
                using var signed = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
                return X509CertificateLoader.LoadCertificate(signed.GetRawCertData());
            }
            catch { }
        }
        return null;
    }

    private static void ImportTrustedPublisherCerts(string dllPath, string catPath, Action<string>? log)
    {
        try
        {
            using var cert = TryReadAuthenticodeCertificate(dllPath, catPath);
            if (cert is null || !cert.Subject.Contains("SignPath", StringComparison.OrdinalIgnoreCase))
                return;

            using var store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            if (store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, validOnly: false).Count == 0)
            {
                store.Add(cert);
                log?.Invoke($"已信任 SignPath Foundation 驱动签名证书（{cert.Thumbprint[..12]}…）。");
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"导入 SignPath 签名证书时出现提示（可忽略）：{ex.Message}");
        }
    }

    private static bool CreateRootEnumeratedDevice(string hardwareId, Action<string>? log)
    {
        var guid = GuidDevClassDisplay;
        var devInfoSet = SetupDiCreateDeviceInfoList(ref guid, IntPtr.Zero);
        if (devInfoSet == new IntPtr(-1) || devInfoSet == IntPtr.Zero)
        {
            log?.Invoke($"SetupDiCreateDeviceInfoList 失败（err={Marshal.GetLastWin32Error()}）。");
            return false;
        }
        try
        {
            var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfoW(devInfoSet, "MttVDD", ref guid, "RemoteFlow Virtual Display", IntPtr.Zero, DicdGenerateId, ref devInfoData))
            {
                log?.Invoke($"SetupDiCreateDeviceInfoW 失败（err={Marshal.GetLastWin32Error()}）。");
                return false;
            }

            // REG_MULTI_SZ 必须以双 '\0' 结尾。
            var hwBytes = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, SpdrpHardwareId, hwBytes, (uint)hwBytes.Length))
            {
                log?.Invoke($"SetupDiSetDeviceRegistryPropertyW 失败（err={Marshal.GetLastWin32Error()}）。");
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

    private static bool SetEnabledInternal(bool enabled, Action<string>? log)
    {
        var devInsts = FindMttVddDevInsts();
        if (devInsts.Count == 0) return false;
        var anyOk = false;
        foreach (var devInst in devInsts)
        {
            var cr = enabled
                ? CM_Enable_DevNode(devInst, 0)
                : CM_Disable_DevNode(devInst, CmDisableUiNotOk);
            if (cr == 0) anyOk = true;
            else log?.Invoke($"CM_{(enabled ? "Enable" : "Disable")}_DevNode 返回 0x{cr:X}");
        }
        return anyOk;
    }

    private static List<uint> FindMttVddDevInsts()
    {
        var result = new List<uint>();
        var guid = GuidDevClassDisplay;
        var devInfoSet = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, 0);
        if (devInfoSet == new IntPtr(-1) || devInfoSet == IntPtr.Zero) return result;
        try
        {
            var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var buf = new byte[1024];
            for (uint i = 0; SetupDiEnumDeviceInfo(devInfoSet, i, ref devInfoData); i++)
            {
                if (SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, SpdrpHardwareId, out _, buf, (uint)buf.Length, out var req)
                    && req >= 2)
                {
                    var text = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(req, (uint)buf.Length));
                    if (text.Contains("MttVDD", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(devInfoData.DevInst);
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
        return result;
    }

    private static void RemoveAllMttVddDevices(Action<string>? log)
    {
        var guid = GuidDevClassDisplay;
        var devInfoSet = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, 0);
        if (devInfoSet == new IntPtr(-1) || devInfoSet == IntPtr.Zero) return;
        try
        {
            var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var buf = new byte[1024];
            for (uint i = 0; SetupDiEnumDeviceInfo(devInfoSet, i, ref devInfoData); i++)
            {
                if (SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, SpdrpHardwareId, out _, buf, (uint)buf.Length, out var req)
                    && req >= 2)
                {
                    var text = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(req, (uint)buf.Length));
                    if (text.Contains("MttVDD", StringComparison.OrdinalIgnoreCase))
                    {
                        CM_Disable_DevNode(devInfoData.DevInst, CmDisableUiNotOk);
                        if (!SetupDiCallClassInstaller(DifRemove, devInfoSet, ref devInfoData))
                        {
                            log?.Invoke($"移除 MttVDD 节点失败（err={Marshal.GetLastWin32Error()}）。");
                        }
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    /// <summary>查询当前活动的 MttVDD 虚拟显示器设备名（如 <c>\\.\DISPLAY2</c>）。</summary>
    public static bool TryFindActiveVirtualDisplayDevice(out string deviceName)
    {
        deviceName = string.Empty;
        for (uint i = 0; i < 128; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevicesW(null, i, ref dd, 0)) break;
            if ((dd.StateFlags & 1 /* DISPLAY_DEVICE_ATTACHED_TO_DESKTOP */) == 0) continue;
            if (dd.DeviceString.Contains("Virtual Display Driver", StringComparison.OrdinalIgnoreCase)
                || dd.DeviceString.Contains("MttVDD", StringComparison.OrdinalIgnoreCase)
                || dd.DeviceString.Contains("IddSampleDriver", StringComparison.OrdinalIgnoreCase))
            {
                deviceName = dd.DeviceName;
                return true;
            }
        }
        return false;
    }

    /// <summary>查询已上线但可能尚未附加到桌面（<c>DISPLAY_DEVICE_ATTACHED_TO_DESKTOP == 0</c>）的 MttVDD 虚拟显示器设备名。</summary>
    private static bool TryFindAnyVirtualDisplayDevice(out string deviceName)
    {
        deviceName = string.Empty;
        for (uint i = 0; i < 128; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevicesW(null, i, ref dd, 0)) break;
            if (dd.DeviceString.Contains("Virtual Display Driver", StringComparison.OrdinalIgnoreCase)
                || dd.DeviceString.Contains("MttVDD", StringComparison.OrdinalIgnoreCase)
                || dd.DeviceString.Contains("IddSampleDriver", StringComparison.OrdinalIgnoreCase))
            {
                deviceName = dd.DeviceName;
                return true;
            }
        }
        return false;
    }

    private static string DescribeDisplayDevicesForLog()
    {
        var items = new List<string>();
        for (uint i = 0; i < 128; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevicesW(null, i, ref dd, 0)) break;
            if (string.IsNullOrWhiteSpace(dd.DeviceName)) continue;
            items.Add($"{dd.DeviceName}={dd.DeviceString}[0x{dd.StateFlags:X}]");
        }
        return items.Count == 0 ? "none" : string.Join("; ", items);
    }

    private static bool TryApplyDisplayResolution(string deviceName, int width, int height, int refreshHz, Action<string>? log, bool logFailure = true)
        => TryApplyDisplayResolution(deviceName, width, height, refreshHz, log, logFailure, out _);

    private static bool TryApplyDisplayResolution(string deviceName, int width, int height, int refreshHz, Action<string>? log, bool logFailure, out bool changed)
    {
        changed = false;
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettingsExW(deviceName, EnumCurrentSettings, ref dm, 0))
                return false;
            var targetHz = (uint)Math.Max(60, refreshHz);
            if (dm.dmPelsWidth == width && dm.dmPelsHeight == height)
            {
                if (dm.dmDisplayFrequency == targetHz)
                    return true;
                // 若宽高已完全一致，先检查驱动模式表是否真的支持目标刷新率；不支持则直接短路保持当前模式，
                // 杜绝因高刷 fallback 到 60Hz 后每秒重复调用 ChangeDisplaySettingsExW 导致画面闪烁与 DXGI 重建！
                if (!SupportsDisplayMode(deviceName, (uint)width, (uint)height, targetHz))
                    return true;
            }

            dm.dmPelsWidth = (uint)width;
            dm.dmPelsHeight = (uint)height;
            dm.dmDisplayFrequency = targetHz;
            dm.dmFields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency;

            var rc = ChangeDisplaySettingsExW(deviceName, ref dm, IntPtr.Zero, CdsUpdateRegistry | CdsGlobal, IntPtr.Zero);
            if (rc != 0)
            {
                // 若目标刷新率频点不匹配则去掉频率约束重试
                dm.dmFields = DmPelsWidth | DmPelsHeight;
                rc = ChangeDisplaySettingsExW(deviceName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
            }
            if (rc == 0)
            {
                changed = true;
                log?.Invoke($"已将虚拟显示器 {deviceName} 分辨率自适应调整为 {width}×{height}。");
                return true;
            }
            if (logFailure)
                log?.Invoke($"调整虚拟显示器分辨率 {width}×{height} 返回码={rc}（保留驱动默认模式）。");
            return false;
        }
        catch (Exception ex)
        {
            log?.Invoke($"调整虚拟显示器分辨率异常：{ex.Message}");
            return false;
        }
    }

    private static bool SupportsDisplayMode(string deviceName, uint width, uint height, uint refreshHz)
    {
        try
        {
            var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            for (uint i = 0; i < 512 && EnumDisplaySettingsExW(deviceName, (int)i, ref mode, 0); i++)
            {
                if (mode.dmPelsWidth == width && mode.dmPelsHeight == height && mode.dmDisplayFrequency == refreshHz)
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 尝试将指定物理显示器临时切换为与主控端视口匹配的原生支持模式（<c>dwFlags = 0</c>，不写注册表，
    /// 首次切换前自动快照原始 <c>DEVMODE</c>，断开或关闭「适配本机分辨率」时由 <see cref="RestorePhysicalDisplayResolution"/> 100% 还原）。
    /// 若物理屏不支持相近分辨率（如 1080p 屏配 2560×1600 或任意窗口尺寸），返回 <c>false</c> 以便上层自动回退到 MttVDD 虚拟屏。
    /// </summary>
    public static bool TryApplyPhysicalDisplayResolution(
        int displayIndex,
        int targetWidth,
        int targetHeight,
        int targetHz,
        out string? summary,
        out bool changed,
        Action<string>? log = null)
    {
        summary = null;
        changed = false;
        lock (OpLock)
        {
            try
            {
                if (!TryFindPhysicalDisplayDevice(displayIndex, out var deviceName))
                    return false;

                var (reqW, reqH) = NormalizeTargetResolution(targetWidth, targetHeight);
                var cur = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (!EnumDisplaySettingsExW(deviceName, EnumCurrentSettings, ref cur, 0))
                    return false;

                // 枚举物理显示器原生支持的所有 32bpp 模式，挑选与目标最贴合（误差 <= 16px 且宽高比误差 < 2%）的模式
                var desiredHz = (uint)NormalizeRefreshHz(targetHz > 0 ? targetHz : (int)Math.Max(60, cur.dmDisplayFrequency));
                var targetAspect = (double)reqW / Math.Max(1, reqH);
                DEVMODE? bestMode = null;
                long bestScore = long.MaxValue;

                var probe = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                for (uint i = 0; i < 1024 && EnumDisplaySettingsExW(deviceName, (int)i, ref probe, 0); i++)
                {
                    if (probe.dmBitsPerPel < 32 || probe.dmPelsWidth < 800 || probe.dmPelsHeight < 480)
                        continue;
                    var dw = Math.Abs((int)probe.dmPelsWidth - reqW);
                    var dh = Math.Abs((int)probe.dmPelsHeight - reqH);
                    if (dw > 16 || dh > 16) continue;
                    var aspect = (double)probe.dmPelsWidth / Math.Max(1, probe.dmPelsHeight);
                    if (Math.Abs(aspect - targetAspect) / targetAspect > 0.02) continue;

                    var hz = probe.dmDisplayFrequency >= 30 ? probe.dmDisplayFrequency : 60u;
                    var hzPenalty = Math.Abs((int)hz - (int)desiredHz);
                    var score = (long)(dw + dh) * 1000L + hzPenalty;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestMode = probe;
                    }
                }

                if (bestMode is not { } matched)
                    return false;

                // 首次变更前保存物理显示器原始模式
                if (_savedPhysicalMode is null)
                {
                    _savedPhysicalMode = new SavedPhysicalDisplayMode(
                        deviceName,
                        cur.dmPelsWidth,
                        cur.dmPelsHeight,
                        cur.dmDisplayFrequency,
                        cur.dmBitsPerPel);
                }

                if (cur.dmPelsWidth == matched.dmPelsWidth
                    && cur.dmPelsHeight == matched.dmPelsHeight
                    && (cur.dmDisplayFrequency == matched.dmDisplayFrequency || targetHz <= 0))
                {
                    summary = $"已匹配物理显示分辨率：{matched.dmPelsWidth}×{matched.dmPelsHeight} @ {matched.dmDisplayFrequency} Hz";
                    return true;
                }

                var applyDm = matched;
                applyDm.dmFields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency;
                var rc = ChangeDisplaySettingsExW(deviceName, ref applyDm, IntPtr.Zero, 0, IntPtr.Zero);
                if (rc != 0)
                {
                    applyDm.dmFields = DmPelsWidth | DmPelsHeight;
                    rc = ChangeDisplaySettingsExW(deviceName, ref applyDm, IntPtr.Zero, 0, IntPtr.Zero);
                }
                if (rc != 0)
                {
                    log?.Invoke($"切换物理显示器 {deviceName} 分辨率至 {matched.dmPelsWidth}×{matched.dmPelsHeight} 失败（rc={rc}）。");
                    return false;
                }

                changed = true;
                summary = $"远程显示分辨率已调整为 {matched.dmPelsWidth}×{matched.dmPelsHeight} @ {matched.dmDisplayFrequency} Hz";
                log?.Invoke($"已临时切换物理显示器 {deviceName} -> {matched.dmPelsWidth}×{matched.dmPelsHeight}@{matched.dmDisplayFrequency}Hz（原始 {_savedPhysicalMode.Value.Width}×{_savedPhysicalMode.Value.Height}）。");
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"物理显示器自适应分辨率异常：{ex.Message}");
                return false;
            }
        }
    }

    /// <summary>还原由 <see cref="TryApplyPhysicalDisplayResolution"/> 临时修改过的物理显示器原始分辨率。</summary>
    public static bool RestorePhysicalDisplayResolution(Action<string>? log = null)
    {
        lock (OpLock)
        {
            if (_savedPhysicalMode is not { } saved)
                return false;

            try
            {
                var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (!EnumDisplaySettingsExW(saved.DeviceName, EnumCurrentSettings, ref dm, 0))
                {
                    log?.Invoke($"物理显示器 {saved.DeviceName} 暂不可读，保留原始分辨率快照待稍后还原。");
                    return false;
                }

                if (dm.dmPelsWidth == saved.Width
                    && dm.dmPelsHeight == saved.Height
                    && dm.dmDisplayFrequency == saved.Frequency)
                {
                    _savedPhysicalMode = null;
                    return false;
                }

                dm.dmPelsWidth = saved.Width;
                dm.dmPelsHeight = saved.Height;
                dm.dmDisplayFrequency = saved.Frequency;
                dm.dmFields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency;
                var rc = ChangeDisplaySettingsExW(saved.DeviceName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
                if (rc != 0)
                {
                    dm.dmFields = DmPelsWidth | DmPelsHeight;
                    rc = ChangeDisplaySettingsExW(saved.DeviceName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
                }
                if (rc == 0)
                    _savedPhysicalMode = null;
                log?.Invoke($"已还原物理显示器 {saved.DeviceName} 原始分辨率 {saved.Width}×{saved.Height}@{saved.Frequency}Hz（rc={rc}）。");
                return rc == 0;
            }
            catch (Exception ex)
            {
                log?.Invoke($"还原物理显示器分辨率异常：{ex.Message}");
                return false;
            }
        }
    }

    private static bool TryFindPhysicalDisplayDevice(int displayIndex, out string deviceName)
    {
        deviceName = string.Empty;
        var list = new List<(string Name, bool IsPrimary, int Left, int Top)>();
        for (uint i = 0; i < 128; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevicesW(null, i, ref dd, 0)) break;
            if ((dd.StateFlags & 1 /* DISPLAY_DEVICE_ATTACHED_TO_DESKTOP */) == 0) continue;
            if (IsVirtualDisplayDeviceString(dd.DeviceString)) continue;
            var isPrimary = (dd.StateFlags & 4 /* DISPLAY_DEVICE_PRIMARY_DEVICE */) != 0;
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            var hasPos = EnumDisplaySettingsExW(dd.DeviceName, EnumCurrentSettings, ref dm, 0);
            list.Add((dd.DeviceName, isPrimary, hasPos ? dm.dmPositionX : int.MaxValue, hasPos ? dm.dmPositionY : int.MaxValue));
        }
        if (list.Count == 0) return false;
        // 与 DxgiScreenCapture.EnumerateMonitors() 保持一致的排序（主屏优先，再按左上坐标），避免多屏索引错位。
        list.Sort((a, b) =>
        {
            var p = b.IsPrimary.CompareTo(a.IsPrimary);
            if (p != 0) return p;
            var x = a.Left.CompareTo(b.Left);
            return x != 0 ? x : a.Top.CompareTo(b.Top);
        });
        deviceName = list[Math.Clamp(displayIndex, 0, list.Count - 1)].Name;
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr deviceInfoSet, string deviceName, ref Guid classGuid, string? deviceDescription,
        IntPtr hwndParent, uint creationFlags, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        byte[] propertyBuffer, uint propertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(
        uint installFunction, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        out uint propertyRegDataType, [Out] byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr hwndParent, string hardwareId, string fullInfPath, uint installFlags, out bool bRebootRequired);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint dnDevInst, uint ulFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsExW(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements, IntPtr pathArray, uint numModeInfoArrayElements, IntPtr modeInfoArray, uint flags);

    private delegate IntPtr LidProbeWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LID_WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public LidProbeWndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LID_MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref LID_WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out LID_MSG lpMsg, IntPtr hwnd, uint filterMin, uint filterMax, uint removeMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref LID_MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);

    /// <summary>
    /// 通过 Windows 原生 CCD 接口（<c>DISPLAYCONFIG_DEVICE_INFO_SET_DPI_SCALE</c>）将指定物理显示器的系统缩放比例
    /// 调整为目标百分比（100% / 125% / 150% / 175% / 200%），并在首次调整前快照原始缩放供退出时自动还原。
    /// </summary>
    public static bool TryApplyDisplayDpiScale(
        int displayIndex,
        int targetScalePercent,
        out bool changed,
        Action<string>? log = null)
    {
        changed = false;
        if (targetScalePercent < 100) return false;
        lock (OpLock)
        {
            if (!TryFindPhysicalDisplayDevice(displayIndex, out var deviceName))
                return false;
            return TryApplyDpiScaleForDeviceLocked(deviceName, targetScalePercent, saveForRestore: true, out changed, log);
        }
    }

    /// <summary>为当前活动的 MttVDD 虚拟显示器应用目标系统 DPI 缩放比例（虚拟屏销毁时随设备消失，不污染物理屏）。</summary>
    public static bool TryApplyVirtualDisplayDpiScale(int targetScalePercent, Action<string>? log = null)
        => TryApplyVirtualDisplayDpiScale(targetScalePercent, out _, log);

    /// <summary>为当前活动的 MttVDD 虚拟显示器应用目标系统 DPI 缩放比例，并返回是否实际发生了变化。</summary>
    public static bool TryApplyVirtualDisplayDpiScale(int targetScalePercent, out bool changed, Action<string>? log = null)
    {
        changed = false;
        if (targetScalePercent < 100) return false;
        lock (OpLock)
        {
            if (!IsVirtualDisplayEnabled() || !TryFindActiveVirtualDisplayDevice(out var deviceName))
                return false;
            return TryApplyDpiScaleForDeviceLocked(deviceName, targetScalePercent, saveForRestore: false, out changed, log);
        }
    }

    /// <summary>还原会话开始前快照的物理显示器原始 DPI 缩放比例。</summary>
    public static bool RestoreDisplayDpiScale(Action<string>? log = null)
    {
        lock (OpLock)
        {
            if (_savedDisplayDpi is not { } saved) return false;
            try
            {
                // 虚拟屏切换拓扑后物理源 ID 可能变更，先按设备名重新解析当前活动源；仅当还原成功才清除快照。
                var adapterId = saved.AdapterId;
                var sourceId = saved.SourceId;
                if (TryResolveDisplayConfigSource(saved.DeviceName, out var liveAdapter, out var liveSource))
                {
                    adapterId = liveAdapter;
                    sourceId = liveSource;
                }
                var setInfo = new DISPLAYCONFIG_SOURCE_DPI_SCALE_SET
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DisplayConfigDeviceInfoSetDpiScale,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DPI_SCALE_SET>(),
                        adapterId = adapterId,
                        id = sourceId,
                    },
                    scaleRel = saved.OriginalScaleRel,
                };
                var rc = DisplayConfigSetDeviceInfo(ref setInfo);
                if (rc == 0)
                    _savedDisplayDpi = null;
                log?.Invoke($"已还原物理显示器 {saved.DeviceName} 原始 DPI 缩放（rel={saved.OriginalScaleRel}, rc={rc}）。");
                return rc == 0;
            }
            catch (Exception ex)
            {
                log?.Invoke($"还原物理显示器 DPI 缩放失败：{ex.Message}");
                return false;
            }
        }
    }

    private static bool TryApplyDpiScaleForDeviceLocked(
        string gdiDeviceName,
        int targetScalePercent,
        bool saveForRestore,
        out bool changed,
        Action<string>? log)
    {
        changed = false;
        try
        {
            if (!TryResolveDisplayConfigSource(gdiDeviceName, out var adapterId, out var sourceId))
                return false;

            var getInfo = new DISPLAYCONFIG_SOURCE_DPI_SCALE_GET
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DisplayConfigDeviceInfoGetDpiScale,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DPI_SCALE_GET>(),
                    adapterId = adapterId,
                    id = sourceId,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref getInfo) != 0)
                return false;

            // 部分显示适配器（远程桌面 / 无 DPI 能力的虚拟屏）返回 min=cur=max=0，表示只支持单一推荐档位。
            // 此时任何 scaleRel 都会被钳制为 0，若直接当作成功会向客户端谎报“已缩放”。必须显式判定为不支持。
            if (getInfo.maxScaleRel <= getInfo.minScaleRel)
            {
                log?.Invoke($"显示器 {gdiDeviceName} 不支持通过 CCD 调整系统缩放（档位范围 {getInfo.minScaleRel}..{getInfo.maxScaleRel}）。");
                return false;
            }

            int recommendedIdx = Math.Clamp(-getInfo.minScaleRel, 0, StandardDpiPercents.Length - 1);
            int targetIdx = 0;
            int bestDiff = int.MaxValue;
            for (int i = 0; i < StandardDpiPercents.Length; i++)
            {
                int diff = Math.Abs(StandardDpiPercents[i] - targetScalePercent);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    targetIdx = i;
                }
            }
            int targetRel = Math.Clamp(targetIdx - recommendedIdx, getInfo.minScaleRel, getInfo.maxScaleRel);
            if (targetRel == getInfo.curScaleRel)
                return true;

            if (saveForRestore && _savedDisplayDpi is null)
            {
                _savedDisplayDpi = new SavedDisplayDpiState(gdiDeviceName, adapterId, sourceId, getInfo.curScaleRel);
            }

            var setInfo = new DISPLAYCONFIG_SOURCE_DPI_SCALE_SET
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DisplayConfigDeviceInfoSetDpiScale,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DPI_SCALE_SET>(),
                    adapterId = adapterId,
                    id = sourceId,
                },
                scaleRel = targetRel,
            };
            int rc = DisplayConfigSetDeviceInfo(ref setInfo);
            if (rc != 0)
            {
                log?.Invoke($"设置显示器 {gdiDeviceName} DPI 缩放 {targetScalePercent}% 失败（rc={rc}）。");
                return false;
            }

            // 回读确认：仅当系统真的切换到目标档位才向客户端报告成功。
            var verify = new DISPLAYCONFIG_SOURCE_DPI_SCALE_GET
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DisplayConfigDeviceInfoGetDpiScale,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DPI_SCALE_GET>(),
                    adapterId = adapterId,
                    id = sourceId,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref verify) != 0 || verify.curScaleRel != targetRel)
            {
                log?.Invoke($"设置显示器 {gdiDeviceName} DPI 缩放 {targetScalePercent}% 后回读不一致（期望 rel={targetRel}，实际 rel={(verify.curScaleRel)}），判定未生效。");
                return false;
            }

            changed = true;
            log?.Invoke($"已将显示器 {gdiDeviceName} 系统缩放调整为 {StandardDpiPercents[Math.Clamp(recommendedIdx + targetRel, 0, StandardDpiPercents.Length - 1)]}%。");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"同步显示器 {gdiDeviceName} DPI 缩放异常：{ex.Message}");
            return false;
        }
    }

    private static bool TrySwitchTopologyToVirtualDisplayOnly(string virtualDeviceName, Action<string>? log)
    {
        const uint QdcAllPaths = 0x00000001;
        const uint DisplayConfigPathActive = 0x00000001;
        const uint ModeIdxInvalid = 0xFFFFFFFF;
        const uint SdcUseSuppliedDisplayConfig = 0x00000020;
        const uint SdcAllowChanges = 0x00000400;

        try
        {
            // 使用 QDC_ALL_PATHS：即使 MttVDD 刚被重新启用、尚未附加到桌面（被旧拓扑记住为未连接），
            // 只要驱动已上报 targetAvailable != 0，就能精确找到并激活它为唯一主屏！
            if (!TryQueryDisplayConfigWithRetry(QdcAllPaths, out var paths, out var pathCount))
                return false;

            for (int i = 0; i < pathCount; i++)
            {
                if (paths[i].targetInfo.targetAvailable == 0)
                    continue;
                var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DisplayConfigDeviceInfoGetSourceName,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                        adapterId = paths[i].sourceInfo.adapterId,
                        id = paths[i].sourceInfo.id,
                    },
                };
                if (DisplayConfigGetDeviceInfo(ref srcName) != 0
                    || !string.Equals(srcName.viewGdiDeviceName, virtualDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var soloPath = paths[i];
                soloPath.flags = DisplayConfigPathActive;
                soloPath.sourceInfo.modeInfoIdx = ModeIdxInvalid;
                soloPath.targetInfo.modeInfoIdx = ModeIdxInvalid;

                var rc = SetDisplayConfig(1, [soloPath], 0, null, SdcApply | SdcUseSuppliedDisplayConfig | SdcAllowChanges);
                if (rc == 0)
                {
                    log?.Invoke($"已通过 CCD 精确切换为虚拟显示器独占拓扑（{virtualDeviceName}，窗口与任务栏已迁入虚拟屏）。");
                    return true;
                }

                log?.Invoke($"CCD 切换虚拟显示器独占拓扑（{virtualDeviceName}）返回 {rc}。");
                return false;
            }

            log?.Invoke($"CCD QDC_ALL_PATHS 中未找到可用虚拟显示器路径（目标 {virtualDeviceName}）。");
        }
        catch (Exception ex)
        {
            log?.Invoke($"CCD 切换虚拟显示器独占拓扑异常：{ex.Message}");
        }
        return false;
    }

    private static bool TryQueryDisplayConfigWithRetry(uint flags, out DISPLAYCONFIG_PATH_INFO[] paths, out uint pathCount)
    {
        const int ErrorInsufficientBuffer = 122;
        paths = [];
        pathCount = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out pathCount, out var modeCount) != 0 || pathCount == 0)
                return false;
            paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            var rc = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (rc == 0) return true;
            if (rc != ErrorInsufficientBuffer) return false;
        }
        return false;
    }

    private static bool TryResolveDisplayConfigSource(string gdiDeviceName, out LUID adapterId, out uint sourceId)
    {
        adapterId = default;
        sourceId = 0;
        const uint QdcOnlyActivePaths = 0x00000002;
        if (!TryQueryDisplayConfigWithRetry(QdcOnlyActivePaths, out var paths, out var pathCount))
            return false;

        for (int i = 0; i < pathCount; i++)
        {
            var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DisplayConfigDeviceInfoGetSourceName,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                    adapterId = paths[i].sourceInfo.adapterId,
                    id = paths[i].sourceInfo.id,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref srcName) == 0
                && string.Equals(srcName.viewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                adapterId = paths[i].sourceInfo.adapterId;
                sourceId = paths[i].sourceInfo.id;
                return true;
            }
        }
        return false;
    }

    private const int DisplayConfigDeviceInfoGetSourceName = 1;
    private const int DisplayConfigDeviceInfoGetDpiScale = -3;
    private const int DisplayConfigDeviceInfoSetDpiScale = -4;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public int type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SOURCE_DPI_SCALE_GET
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public int minScaleRel;
        public int curScaleRel;
        public int maxScaleRel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SOURCE_DPI_SCALE_SET
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public int scaleRel;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        [In] DISPLAYCONFIG_PATH_INFO[]? pathArray,
        uint numModeInfoArrayElements,
        [In] DISPLAYCONFIG_MODE_INFO[]? modeInfoArray,
        uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DPI_SCALE_GET requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DPI_SCALE_SET setPacket);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}
