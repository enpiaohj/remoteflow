using System.Reflection;

namespace RemoteFlow.Presentation;

internal static class AppVersionInfo
{
    public static string DisplayVersion { get; } = ReadDisplayVersion();

    private static string ReadDisplayVersion()
    {
        var assembly = typeof(AppVersionInfo).Assembly;
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return informationalVersion?.Split('+', 2)[0] ?? assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }
}
