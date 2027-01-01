using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.App.Services;
using Xunit;

namespace RemoteFlow.IntegrationTests.Windows;

public sealed class SharedWebView2SettingsTests
{
    [Fact]
    public void TryApplyOptionalSetting_returns_true_when_setter_succeeds()
    {
        var applied = false;
        var ok = SharedWebView2Environment.TryApplyOptionalSetting(
            () => applied = true,
            "AreBrowserAcceleratorKeysEnabled",
            NullLogger.Instance);

        Assert.True(ok);
        Assert.True(applied);
    }

    [Fact]
    public void TryApplyOptionalSetting_swallows_legacy_webview2_interface_cast_and_not_implemented_errors()
    {
        Assert.False(SharedWebView2Environment.TryApplyOptionalSetting(
            () => throw new InvalidCastException("Unable to cast to ICoreWebView2Settings3."),
            "AreBrowserAcceleratorKeysEnabled",
            NullLogger.Instance));

        Assert.False(SharedWebView2Environment.TryApplyOptionalSetting(
            () => throw new NotImplementedException("0x80004001"),
            "IsSwipeNavigationEnabled",
            NullLogger.Instance));

        Assert.False(SharedWebView2Environment.TryApplyOptionalSetting(
            () => throw new COMException("E_NOTIMPL", unchecked((int)0x80004001)),
            "AreBrowserAcceleratorKeysEnabled",
            NullLogger.Instance));
    }

    [Fact]
    public void TryApplyOptionalSetting_rethrows_unrelated_exceptions()
    {
        Assert.Throws<ObjectDisposedException>(() =>
            SharedWebView2Environment.TryApplyOptionalSetting(
                () => throw new ObjectDisposedException("CoreWebView2"),
                "AreDevToolsEnabled",
                NullLogger.Instance));
    }
}
