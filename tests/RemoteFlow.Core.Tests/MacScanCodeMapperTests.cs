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
        Assert.False(MacStreamProtocol.IsAgentBuildOutdated(MacStreamProtocol.CurrentAgentBuild));
        Assert.False(MacStreamProtocol.IsAgentBuildOutdated("0.2.8"));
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
}
