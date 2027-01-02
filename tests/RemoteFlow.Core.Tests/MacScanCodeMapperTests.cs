using RemoteFlow.Core.MacStream;
using Xunit;

namespace RemoteFlow.Core.Tests;

public sealed class MacScanCodeMapperTests
{
    [Theory]
    [InlineData((ushort)0x2A, false, false, "ShiftLeft")]
    [InlineData((ushort)0x36, false, false, "ShiftRight")]
    [InlineData((ushort)0x35, false, false, "Slash")]
    [InlineData((ushort)0x33, false, false, "Comma")]
    [InlineData((ushort)0x34, false, false, "Period")]
    [InlineData((ushort)0x27, false, false, "Semicolon")]
    [InlineData((ushort)0x28, false, false, "Quote")]
    [InlineData((ushort)0x3A, false, false, "CapsLock")]
    [InlineData((ushort)0x1D, false, false, "ControlLeft")]
    [InlineData((ushort)0x1D, false, true, "MetaLeft")]
    [InlineData((ushort)0x1D, true, true, "MetaRight")]
    [InlineData((ushort)0x5B, true, true, "ControlLeft")]
    [InlineData((ushort)0x5B, true, false, "MetaLeft")]
    [InlineData((ushort)0x48, true, false, "ArrowUp")]
    [InlineData((ushort)0x1C, true, false, "NumpadEnter")]
    [InlineData((ushort)0x35, true, false, "NumpadDivide")]
    public void TryMap_TranslatesHardwareScanCodesAndCtrlToCmd(ushort scanCode, bool isExtended, bool ctrlToCmd, string expected)
    {
        Assert.True(MacScanCodeMapper.TryMap(scanCode, isExtended, ctrlToCmd, out var code));
        Assert.Equal(expected, code);
    }

    [Fact]
    public void ComputeModifierMask_CombinesActiveModifierBits()
    {
        Assert.Equal(0, MacScanCodeMapper.ComputeModifierMask([]));
        Assert.Equal(MacScanCodeMapper.ModShift, MacScanCodeMapper.ComputeModifierMask(["ShiftLeft"]));
        Assert.Equal(
            MacScanCodeMapper.ModShift | MacScanCodeMapper.ModMeta | MacScanCodeMapper.ModAlt,
            MacScanCodeMapper.ComputeModifierMask(["ShiftRight", "MetaLeft", "AltLeft"]));
        Assert.True(MacScanCodeMapper.IsModifierCode("ShiftLeft"));
        Assert.True(MacScanCodeMapper.IsModifierCode("MetaRight"));
        Assert.False(MacScanCodeMapper.IsModifierCode("Slash"));
    }

    [Fact]
    public void MacStreamProtocol_DetectsOutdatedAgentRevision()
    {
        Assert.Equal(45, MacStreamProtocol.ParseRevisionNumber("0.2.0-r45"));
        Assert.Equal(37, MacStreamProtocol.ParseRevisionNumber("0.2.0-r37"));
        Assert.Equal(0, MacStreamProtocol.ParseRevisionNumber("0.52.2-rc.36"));

        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.0-r37"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.0-r47"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.1"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.2"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.3"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.4"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.5"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.6"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.7"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.8"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.9"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.10"));
        Assert.True(MacStreamProtocol.IsAgentBuildOutdated("0.2.11"));
        Assert.False(MacStreamProtocol.IsAgentBuildOutdated(MacStreamProtocol.CurrentAgentBuild));
        Assert.False(MacStreamProtocol.IsAgentBuildOutdated("0.2.12"));
        Assert.False(MacStreamProtocol.IsAgentBuildOutdated("0.3.0"));
        Assert.False(MacStreamProtocol.IsAgentBuildOutdated(""));
    }

    [Fact]
    public void HighRefreshProtocols_NormalizeAndScaleBitrate()
    {
        Assert.Equal(0, RemoteFlow.Core.WinStream.WinStreamProtocol.NormalizeRefreshRate(0));
        Assert.Equal(60, RemoteFlow.Core.WinStream.WinStreamProtocol.NormalizeRefreshRate(60));
        Assert.Equal(90, RemoteFlow.Core.WinStream.WinStreamProtocol.NormalizeRefreshRate(90));
        Assert.Equal(120, RemoteFlow.Core.WinStream.WinStreamProtocol.NormalizeRefreshRate(120));
        Assert.Equal(144, RemoteFlow.Core.WinStream.WinStreamProtocol.NormalizeRefreshRate(144));
        Assert.Equal(120, MacStreamProtocol.NormalizeRefreshRate(144));

        var (_, _, autoFps, autoKbps) = RemoteFlow.Core.WinStream.WinStreamProtocol.ComputeEffectiveProfile(
            RemoteFlow.Core.WinStream.WinStreamQuality.Ultra, requestedFps: 0, displayRefreshHz: 144, singleLayerHighRefresh: false);
        Assert.Equal(144, autoFps);
        Assert.True(autoKbps > 80_000);

        var (_, _, slFps, slKbps) = RemoteFlow.Core.WinStream.WinStreamProtocol.ComputeEffectiveProfile(
            RemoteFlow.Core.WinStream.WinStreamQuality.Ultra, requestedFps: 120, displayRefreshHz: 60, singleLayerHighRefresh: true);
        Assert.Equal(120, slFps);
        Assert.True(slKbps > autoKbps || slKbps >= 100_000);
    }

    [Fact]
    public void DisplayScaleAndResolutionPreset_NormalizeAndParseAccurately()
    {
        Assert.Equal(0, MacStreamProtocol.NormalizeDisplayScalePercent(0));
        Assert.Equal(100, MacStreamProtocol.NormalizeDisplayScalePercent(100));
        Assert.Equal(125, MacStreamProtocol.NormalizeDisplayScalePercent(125));
        Assert.Equal(150, MacStreamProtocol.NormalizeDisplayScalePercent(150));
        Assert.Equal(175, MacStreamProtocol.NormalizeDisplayScalePercent(175));
        Assert.Equal(200, MacStreamProtocol.NormalizeDisplayScalePercent(200));
        Assert.Equal(200, MacStreamProtocol.NormalizeDisplayScalePercent(250));

        Assert.True(MacStreamProtocol.TryParseResolutionPreset("1920x1080", out var w1, out var h1));
        Assert.Equal((1920, 1080), (w1, h1));
        Assert.True(MacStreamProtocol.TryParseResolutionPreset("2560×1440", out var w2, out var h2));
        Assert.Equal((2560, 1440), (w2, h2));
        Assert.False(MacStreamProtocol.TryParseResolutionPreset("", out _, out _));
        Assert.False(MacStreamProtocol.TryParseResolutionPreset("320x240", out _, out _));
        Assert.False(MacStreamProtocol.TryParseResolutionPreset("invalid", out _, out _));
        Assert.Equal("2560 × 1440", MacStreamProtocol.FormatResolutionPresetLabel("2560x1440"));
    }

    [Theory]
    [InlineData(2880, 1344, 2880, 1344, 2.00, 150)] // 2.8K 200% 窗口：避免 1440×672 过挤，自动落至 150%（1920×896）
    [InlineData(2880, 1584, 2880, 1584, 2.00, 175)] // 2.8K 200% 全屏：1646×905
    [InlineData(2560, 1380, 2560, 1380, 1.50, 150)] // 2.5K 150% 笔记本窗口：1706×920
    [InlineData(2558, 1288, 2558, 1288, 1.25, 125)] // 27" 2K 125% 窗口：2046×1030
    [InlineData(2560, 1288, 2560, 1288, 1.00, 100)] // 27" 2K 100% 窗口
    [InlineData(3840, 1980, 3840, 1980, 1.50, 150)] // 27" 4K 150% 窗口：2560×1320
    [InlineData(3840, 1980, 3840, 1980, 2.00, 200)] // 27" 4K 200% 窗口：1920×990
    [InlineData(3840, 2160, 3840, 2160, 1.00, 150)] // 未缩放 4K 保护：自动升至 150%（2560×1440）避免字号过小
    [InlineData(3440, 1300, 3440, 1300, 1.00, 100)] // 34" 带鱼屏 100%：不误触发 4K 上浮
    [InlineData(1920, 960, 1920, 960, 1.25, 100)]   // 1080p 125% 窗口：回落 100% 保持完整工作区
    [InlineData(1920, 1080, 2880, 1344, 2.00, 125)] // 2.8K@200% 下选 1080p 预设：1536×864 而非 960×540
    [InlineData(2560, 1440, 2880, 1344, 2.00, 150)] // 2.8K@200% 下选 2K 预设：1706×960 而非 1280×720
    [InlineData(3840, 2160, 2880, 1344, 2.00, 200)] // 2.8K@200% 下选 4K 预设：1920×1080 2x Retina
    [InlineData(3840, 2160, 1920, 960, 1.00, 200)]  // 1080p@100% 下选 4K 预设：光学补偿 200% 维持可读字号
    [InlineData(1440, 900, 2880, 1344, 2.00, 100)]  // 2.8K@200% 下选 1440×900 预设：保持 100% 不缩成 720×450
    public void ResolveOptimalDisplayScalePercent_ComputesErgonomicScale(
        int targetW, int targetH, int canvasW, int canvasH, double localDpi, int expectedPercent)
    {
        var actual = MacStreamProtocol.ResolveOptimalDisplayScalePercent(targetW, targetH, canvasW, canvasH, localDpi);
        Assert.Equal(expectedPercent, actual);
    }
}
