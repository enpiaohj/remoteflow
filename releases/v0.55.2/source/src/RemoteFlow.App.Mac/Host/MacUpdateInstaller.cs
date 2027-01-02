using System.Diagnostics;
using AppKit;
using Foundation;
using RemoteFlow.Presentation.Host;

namespace RemoteFlow.App.Mac.Host;

/// <summary>
/// macOS 更新落地：下载校验好的 DMG 镜像后在访达/系统挂载打开，并支持打开 GitHub Releases 下载页。
/// </summary>
public sealed class MacUpdateInstaller : IUpdateInstaller
{
    private string? _pendingPackagePath;

    public bool CanSelfUpdate => true;

    public void Apply(string verifiedPackagePath)
    {
        if (string.IsNullOrWhiteSpace(verifiedPackagePath) || !File.Exists(verifiedPackagePath))
        {
            throw new FileNotFoundException("更新包文件不存在。", verifiedPackagePath);
        }

        _pendingPackagePath = verifiedPackagePath;
    }

    public void Restart()
    {
        if (!string.IsNullOrWhiteSpace(_pendingPackagePath) && File.Exists(_pendingPackagePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("/usr/bin/open", _pendingPackagePath)
                {
                    UseShellExecute = false,
                });
            }
            catch
            {
                NSWorkspace.SharedWorkspace.ActivateFileViewer(new[] { NSUrl.FromFilename(_pendingPackagePath) });
            }
        }
    }

    public void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                NSWorkspace.SharedWorkspace.OpenUrl(new NSUrl(uri.AbsoluteUri)));
        }
    }
}
