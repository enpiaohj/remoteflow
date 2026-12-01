using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Presentation.Terminal;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class TerminalThemeTests
{
    /// <summary>除 PowerShell 同款（沿用官方色值）外，每套主题的前景色对背景至少 4.5:1。</summary>
    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    [InlineData("darkGray")]
    [InlineData("black")]
    [InlineData("navy")]
    [InlineData("solarizedDark")]
    public void 主题前景色对背景的对比度达到正文标准(string name)
    {
        using var workspace = new TempWorkspace();
        TerminalAssetStore.ExtractTo(workspace.Root);
        var page = File.ReadAllText(Path.Combine(workspace.Root, "terminal.html"));
        var block = Regex.Match(page, @"\n      " + name + @": \{(.*?)\}", RegexOptions.Singleline).Groups[1].Value;
        var colors = Regex.Matches(block, @"(\w+): '(#[0-9A-Fa-f]{6})'")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var background = colors["background"];
        var dark = Luminance(background) < 0.2;

        // 深色底上的 ANSI black 本来就用作底色，不要求可读。
        var low = colors
            .Where(c => c.Key is not ("background" or "cursor" or "cursorAccent" or "selectionBackground")
                        && !(dark && c.Key == "black")
                        && Contrast(c.Value, background) < 4.5)
            .Select(c => $"{c.Key} {c.Value}");

        Assert.Empty(low);
    }

    [Fact]
    public async Task PowerShell同款主题能保存读回_且落盘的主题名旧版本认识()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "settings.json");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        await store.SaveAsync(new AppSettings { SshTerminalTheme = SshTerminalTheme.Campbell });

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("DarkGray", json.RootElement.GetProperty("SshTerminalTheme").GetString());
        Assert.Equal(SshTerminalTheme.Campbell, store.Load().SshTerminalTheme);
    }

    [Fact]
    public async Task 改回其他主题后不再使用PowerShell同款_旧设置文件照常读取()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "settings.json");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        var settings = new AppSettings { SshTerminalTheme = SshTerminalTheme.Campbell };
        settings.SshTerminalTheme = SshTerminalTheme.Navy;
        await store.SaveAsync(settings);
        Assert.Equal(SshTerminalTheme.Navy, store.Load().SshTerminalTheme);

        await File.WriteAllTextAsync(path, """{ "SshTerminalTheme": "SolarizedDark" }""");
        Assert.Equal(SshTerminalTheme.SolarizedDark, store.Load().SshTerminalTheme);
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int index)
        {
            var v = int.Parse(hex.AsSpan(index, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }
}
