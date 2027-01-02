using AppKit;
using RemoteFlow.Core.Models;

namespace RemoteFlow.App.Mac;

/// <summary>
/// RemoteFlow for macOS 语义调色板 —— 1:1 对齐 Windows 版 <c>Theme.Light.xaml</c> / <c>Theme.Dark.xaml</c>：
/// 浅色：机身与侧栏 <c>#F3F3F3</c>、工作区/卡片/检查器 <c>#FFFFFF</c>、品牌靛蓝 <c>#3352CE</c>；
/// 深色：机身与侧栏 <c>#15171C</c>、工作区/卡片/检查器 <c>#1D2027</c>、品牌浅靛 <c>#8098F5</c>（反色字 <c>#0E1433</c>）。
/// </summary>
internal static class Palette
{
    public static WindowMaterial Material { get; set; } = WindowMaterial.Solid;
    public static int Transparency { get; set; } = 0;

    public static bool IsDark(NSView view)
    {
        var name = view.EffectiveAppearance.Name;
        return name == NSAppearance.NameDarkAqua
            || name == NSAppearance.NameVibrantDark
            || name == NSAppearance.NameAccessibilityHighContrastDarkAqua
            || name == NSAppearance.NameAccessibilityHighContrastVibrantDark;
    }

    public static bool IsGlass => Material != WindowMaterial.Solid;

    private static NSColor Rgb(int hex, float alpha = 1f) => NSColor.FromSrgb(
        ((hex >> 16) & 0xFF) / 255f,
        ((hex >> 8) & 0xFF) / 255f,
        (hex & 0xFF) / 255f,
        alpha);

    // 不可变 sRGB 语义色静态缓存：避免滚动/悬停热路径每帧分配 ObjC NSColor / NSArray。
    private static readonly NSColor C15171C = Rgb(0x15171C);
    private static readonly NSColor CF3F3F3 = Rgb(0xF3F3F3);
    private static readonly NSColor C1D2027 = Rgb(0x1D2027);
    private static readonly NSColor CFFFFFF = Rgb(0xFFFFFF);
    private static readonly NSColor C23272F = Rgb(0x23272F);
    private static readonly NSColor CF7F7F7 = Rgb(0xF7F7F7);
    private static readonly NSColor C2A2F38 = Rgb(0x2A2F38);
    private static readonly NSColor CEBEBEB = Rgb(0xEBEBEB);
    private static readonly NSColor C232A46 = Rgb(0x232A46);
    private static readonly NSColor CE7EDFB = Rgb(0xE7EDFB);
    private static readonly NSColor C202942 = Rgb(0x202942);
    private static readonly NSColor CF1F5FE = Rgb(0xF1F5FE);
    private static readonly NSColor C282D36 = Rgb(0x282D36);
    private static readonly NSColor CE5E5E5 = Rgb(0xE5E5E5);
    private static readonly NSColor C333944 = Rgb(0x333944);
    private static readonly NSColor CD6D6D6 = Rgb(0xD6D6D6);
    private static readonly NSColor C8098F5 = Rgb(0x8098F5);
    private static readonly NSColor C3352CE = Rgb(0x3352CE);
    private static readonly NSColor C9AACF7 = Rgb(0x9AACF7);
    private static readonly NSColor C2C46B4 = Rgb(0x2C46B4);
    private static readonly NSColor CEAEEFB = Rgb(0xEAEEFB);
    private static readonly NSColor CF2F4F8 = Rgb(0xF2F4F8);
    private static readonly NSColor C1A1A1A = Rgb(0x1A1A1A);
    private static readonly NSColor CA8B1C1 = Rgb(0xA8B1C1);
    private static readonly NSColor C5B5B5B = Rgb(0x5B5B5B);
    private static readonly NSColor C78818F = Rgb(0x78818F);
    private static readonly NSColor C868686 = Rgb(0x868686);
    private static readonly NSColor C0E1433 = Rgb(0x0E1433);
    private static readonly NSColor C3FBF7F = Rgb(0x3FBF7F);
    private static readonly NSColor C12794F = Rgb(0x12794F);
    private static readonly NSColor C3FBF7FSoft = C3FBF7F.ColorWithAlphaComponent(0.14f);
    private static readonly NSColor C12794FSoft = C12794F.ColorWithAlphaComponent(0.14f);
    private static readonly NSColor CE0A030 = Rgb(0xE0A030);
    private static readonly NSColor C985900 = Rgb(0x985900);
    private static readonly NSColor CF2726A = Rgb(0xF2726A);
    private static readonly NSColor CC4342A = Rgb(0xC4342A);
    private static readonly NSColor CF2C037 = Rgb(0xF2C037);
    private static readonly NSColor C35BE8C = Rgb(0x35BE8C);
    private static readonly NSColor C0E7C57 = Rgb(0x0E7C57);
    private static readonly NSColor CA98BEA = Rgb(0xA98BEA);
    private static readonly NSColor C7A4FC4 = Rgb(0x7A4FC4);

    // ── 面（Surface，与 Windows Theme.*.xaml 完全一致）──────────────

    /// <summary>顶栏统一标签栏底色（Bg.Base：#F3F3F3 / #15171C）。</summary>
    public static NSColor TitlebarBg(NSView v) => IsDark(v) ? C15171C : CF3F3F3;

    /// <summary>左侧资源栏与底部状态栏底色（Bg.Sidebar：#F3F3F3 / #15171C）。</summary>
    public static NSColor SidebarBg(NSView v) => IsDark(v) ? C15171C : CF3F3F3;

    /// <summary>右侧详情检查器底色（Bg.Layer：#FFFFFF / #1D2027）。</summary>
    public static NSColor InspectorBg(NSView v) => IsDark(v) ? C1D2027 : CFFFFFF;

    /// <summary>整窗机身底色（Bg.Base：#F3F3F3 / #15171C）。</summary>
    public static NSColor BgBase(NSView v) => IsDark(v) ? C15171C : CF3F3F3;

    /// <summary>中央工作区底面（Bg.Workspace：#FFFFFF / #1D2027）。</summary>
    public static NSColor BgWorkspace(NSView v) => IsDark(v) ? C1D2027 : CFFFFFF;

    /// <summary>卡片表面 / 激活标签表面（Bg.Layer：#FFFFFF / #1D2027）。</summary>
    public static NSColor BgLayer(NSView v) => IsDark(v) ? C1D2027 : CFFFFFF;

    /// <summary>轻量凹陷底（搜索框 / 标签胶囊 / 表头内嵌：#F7F7F7 / #23272F）。</summary>
    public static NSColor BgSubtle(NSView v) => IsDark(v) ? C23272F : CF7F7F7;

    public static NSColor BgHover(NSView v)
        => IsDark(v) ? C2A2F38 : CEBEBEB;

    public static NSColor BgSelected(NSView v)
        => IsDark(v) ? C232A46 : CE7EDFB;

    public static NSColor BgRowSelected(NSView v)
        => IsDark(v) ? C202942 : CF1F5FE;

    // ── 描边（Stroke）────────────────────────────────────────────

    public static NSColor StrokeSubtle(NSView v)
        => IsDark(v) ? C282D36 : CE5E5E5;

    public static NSColor StrokeDefault(NSView v)
        => IsDark(v) ? C333944 : CD6D6D6;

    // ── 品牌色与文字（Brand & Text）──────────────────────────────

    public static NSColor BrandDefault(NSView v) => IsDark(v) ? C8098F5 : C3352CE;
    public static NSColor BrandHover(NSView v) => IsDark(v) ? C9AACF7 : C2C46B4;
    public static NSColor BrandSubtle(NSView v) => IsDark(v) ? C232A46 : CEAEEFB;

    public static NSColor TextPrimary(NSView v) => IsDark(v) ? CF2F4F8 : C1A1A1A;
    public static NSColor TextSecondary(NSView v) => IsDark(v) ? CA8B1C1 : C5B5B5B;
    public static NSColor TextTertiary(NSView v) => IsDark(v) ? C78818F : C868686;
    public static NSColor TextOnAccent(NSView v) => IsDark(v) ? C0E1433 : CFFFFFF;

    // ── 状态与协议语义色（与 Windows Theme.*.xaml 逐字一致）────────

    public static NSColor StatusSuccess(NSView v) => IsDark(v) ? C3FBF7F : C12794F;
    public static NSColor StatusSuccessSoft(NSView v) => IsDark(v) ? C3FBF7FSoft : C12794FSoft;
    public static NSColor StatusWarning(NSView v) => IsDark(v) ? CE0A030 : C985900;
    public static NSColor StatusDanger(NSView v) => IsDark(v) ? CF2726A : CC4342A;
    public static NSColor StatusInfo(NSView v) => IsDark(v) ? C8098F5 : C3352CE;
    public static NSColor StatusIdle(NSView v) => IsDark(v) ? C78818F : C868686;
    public static NSColor AccentFavorite() => CF2C037;

    public static NSColor ProtocolRdp(NSView v) => IsDark(v) ? C8098F5 : C3352CE;
    public static NSColor ProtocolSsh(NSView v) => IsDark(v) ? C35BE8C : C0E7C57;
    public static NSColor ProtocolVnc(NSView v) => IsDark(v) ? CA98BEA : C7A4FC4;

    public static NSColor StatusByKey(NSView v, string? brushKey) => brushKey switch
    {
        "Status.Success" => StatusSuccess(v),
        "Status.Info" or "Brand.Default" => StatusInfo(v),
        "Status.Warning" => StatusWarning(v),
        "Status.Danger" => StatusDanger(v),
        _ => StatusIdle(v),
    };

    // ── 兼容旧调用点 ─────────────────────────────────────────────

    public static NSColor PageGround(NSView v) => BgWorkspace(v);
    public static NSColor CardSurface(NSView v) => BgLayer(v);
    public static NSColor InsetFill(NSView v) => BgSubtle(v);
    public static NSColor Hairline(NSView v) => StrokeSubtle(v);
    public static NSColor RowHover(NSView v) => BgHover(v);
    public static NSColor RowSelected(NSView v) => BgRowSelected(v);

    public static void With(NSView view, Action body)
    {
#pragma warning disable CA1422
        var prev = NSAppearance.CurrentAppearance;
        NSAppearance.CurrentAppearance = view.EffectiveAppearance;
        try
        {
            body();
        }
        finally
        {
            NSAppearance.CurrentAppearance = prev;
        }
#pragma warning restore CA1422
    }
}
