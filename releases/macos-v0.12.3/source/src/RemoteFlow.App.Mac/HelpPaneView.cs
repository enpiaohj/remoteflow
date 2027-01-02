using AppKit;

namespace RemoteFlow.App.Mac;

/// <summary>帮助与快捷键速查页 —— 对齐 Windows 版 <c>HelpPage.xaml</c> 现代卡片式视觉。</summary>
public sealed class HelpPaneView : NSView
{
    public HelpPaneView()
    {
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        RefreshGround();

        var header = WinStyle.PageHeader("帮助与快捷键", "常用快捷键与核心能力速查指南。");

        var shortcutsCard = MakeTextCard("常用快捷键", """
            ⌘K              打开命令面板（快速搜索设备、会话与直连）
            ⌘N              新建远程连接
            ⌘,              打开设置
            ⌘⌥S             显示 / 隐藏左侧导航栏
            ⌘⌥L             显示 / 隐藏连接资源与列表栏
            ⌃⌘F             进入 / 退出会话全屏（顶部悬停唤出 HUD 胶囊条）
            ⇧⌘W             断开当前会话
            """, monospace: true);

        var guideCard = MakeTextCard("核心能力说明", """
            • 托管设备与 P2P 点对点直连
              在「设置 → 云同步」登录并解锁 AppsCloud 账号后，可在「设置 → P2P 直连」开启本机被控模式，
              或直接在连接工作台的「托管设备」分组中免公网 IP 直连同账号的 Windows / macOS 设备。

            • Windows / Mac 高速画面（WebCodecs + WebGL2）
              支持硬件加速 60 FPS 低延迟远程画面、双向剪贴板同步与自适应画质；全屏顶部悬停唤出实时性能 HUD。

            • SFTP 文件传输
              在 SSH 连接右键菜单点击「打开 SFTP 文件传输」即可打开双向文件面板。

            • 反向隧道与网络代理
              「反向隧道」基于 macOS 用户级 LaunchAgent + OpenSSH，无需管理员权限即可常驻端口转发；
              「设置 → 网络代理」支持 Hysteria2 节点管理、分享链接导入导出与远程 Linux 一键部署。
            """, monospace: false);

        AddSubview(header);
        AddSubview(shortcutsCard);
        AddSubview(guideCard);

        NSLayoutConstraint.ActivateConstraints(new[]
        {
            header.TopAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.TopAnchor, 20),
            header.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            header.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor, -28),

            shortcutsCard.TopAnchor.ConstraintEqualTo(header.BottomAnchor, 16),
            shortcutsCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            shortcutsCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -28),

            guideCard.TopAnchor.ConstraintEqualTo(shortcutsCard.BottomAnchor, 12),
            guideCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            guideCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -28),
        });
    }

    private static WinStyle.Card MakeTextCard(string title, string content, bool monospace)
    {
        var card = new WinStyle.Card();
        var titleLbl = WinStyle.Label(title, 13.5f, NSFontWeight.Semibold, NSColor.Label);
        var bodyLbl = new NSTextField
        {
            StringValue = content,
            Bordered = false, Editable = false, Selectable = true, DrawsBackground = false,
            Font = monospace ? NSFont.UserFixedPitchFontOfSize(12.5f) : NSFont.SystemFontOfSize(12.5f),
            TextColor = NSColor.SecondaryLabel,
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var stack = WinStyle.VStack(10, titleLbl, bodyLbl);
        card.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            stack.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor, 20),
            stack.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor, -20),
            stack.TopAnchor.ConstraintEqualTo(card.TopAnchor, 16),
            stack.BottomAnchor.ConstraintEqualTo(card.BottomAnchor, -16),
            bodyLbl.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor),
        });
        return card;
    }

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshGround();
    }

    private void RefreshGround() => Palette.With(this, () =>
        Layer!.BackgroundColor = Palette.BgBase(this).CGColor);
}
