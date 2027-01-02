using System.Security;
using Foundation;
using RemoteFlow.Presentation.Host;

namespace RemoteFlow.App.Mac.Host;

/// <summary>
/// macOS 登录自启服务：通过写入 / 删除用户级 LaunchAgent
/// （<c>~/Library/LaunchAgents/com.remoteflow.mac.plist</c>）实现开机自动启动。
/// </summary>
public sealed class MacLaunchOnStartupService : ILaunchOnStartupService
{
    public const string StartupArgument = "--startup";

    private static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "LaunchAgents", "com.remoteflow.mac.plist");

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            if (File.Exists(PlistPath))
            {
                File.Delete(PlistPath);
            }
            return;
        }

        var exe = NSBundle.MainBundle.ExecutablePath ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            throw new InvalidOperationException("无法确定当前应用程序路径，无法设置开机自启。");
        }

        var dir = Path.GetDirectoryName(PlistPath)!;
        Directory.CreateDirectory(dir);

        var plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key>
              <string>com.remoteflow.mac</string>
              <key>ProgramArguments</key>
              <array>
                <string>{SecurityElement.Escape(exe)}</string>
                <string>{StartupArgument}</string>
              </array>
              <key>RunAtLoad</key>
              <true/>
              <key>KeepAlive</key>
              <false/>
            </dict>
            </plist>
            """;

        File.WriteAllText(PlistPath, plist);
    }
}
