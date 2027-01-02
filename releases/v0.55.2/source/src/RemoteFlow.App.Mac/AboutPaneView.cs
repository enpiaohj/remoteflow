using AppKit;
using Foundation;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>关于与软件更新页面 —— 对齐 Windows 版 <c>AboutPage.xaml</c> 现代卡片式视觉。</summary>
public sealed class AboutPaneView : NSView
{
    private readonly bool _embedded;

    public AboutPaneView(UpdateViewModel updateVm, bool embeddedInSettings = false)
    {
        _embedded = embeddedInSettings;
        TranslatesAutoresizingMaskIntoConstraints = false;
        WantsLayer = true;
        RefreshGround();

        var header = embeddedInSettings
            ? null
            : WinStyle.PageHeader("关于 RemoteFlow", "统一远程连接工作台 · macOS 原生 AppKit（RDP / SSH / VNC / 高速画面 / P2P 直连）");

        var ver = NSBundle.MainBundle.InfoDictionary?["CFBundleShortVersionString"]?.ToString() ?? updateVm.CurrentVersionText.TrimStart('v');
        var build = NSBundle.MainBundle.InfoDictionary?["CFBundleVersion"]?.ToString() ?? "";

        var versionLabel = WinStyle.Label($"当前版本：v{ver}（Build {build}）", 14, NSFontWeight.Semibold, NSColor.Label);
        var statusLabel = WinStyle.Label(updateVm.StatusText, 12.5f, NSFontWeight.Regular, NSColor.SecondaryLabel);
        statusLabel.LineBreakMode = NSLineBreakMode.ByWordWrapping;
        statusLabel.PreferredMaxLayoutWidth = 580;

        var checkBtn = new WinStyle.Button("检查更新", () => updateVm.CheckCommand.Execute(null), WinStyle.ButtonKind.Primary, "arrow.clockwise");
        var installBtn = new WinStyle.Button("下载并安装更新", () => updateVm.InstallCommand.Execute(null), WinStyle.ButtonKind.Secondary, "arrow.down.circle");
        var openPageBtn = new WinStyle.Button("打开 GitHub 发布页", () => updateVm.OpenReleasePageCommand.Execute(null), WinStyle.ButtonKind.Secondary, "safari");

        var autoCheck = new NSSwitch
        {
            State = updateVm.AutoCheck ? (nint)1 : (nint)0,
            ControlSize = NSControlSize.Small,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        autoCheck.Activated += (_, _) => updateVm.AutoCheck = autoCheck.State != 0;
        var autoCheckRow = WinStyle.HStack(10, autoCheck, WinStyle.Label("启动时与运行期间自动检查新版本", 12.5f, NSFontWeight.Regular, NSColor.Label));

        var updateCard = new WinStyle.Card();
        var updateStack = WinStyle.VStack(10, versionLabel, autoCheckRow, statusLabel, WinStyle.HStack(10, checkBtn, installBtn, openPageBtn));
        updateCard.AddSubview(updateStack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            updateStack.LeadingAnchor.ConstraintEqualTo(updateCard.LeadingAnchor, 20),
            updateStack.TrailingAnchor.ConstraintLessThanOrEqualTo(updateCard.TrailingAnchor, -20),
            updateStack.TopAnchor.ConstraintEqualTo(updateCard.TopAnchor, 18),
            updateStack.BottomAnchor.ConstraintEqualTo(updateCard.BottomAnchor, -18),
        });

        var notesTitle = WinStyle.Label("版本更新说明", 13, NSFontWeight.Semibold, NSColor.Label);
        var notesView = new NSTextView
        {
            Editable = false,
            DrawsBackground = false,
            Font = NSFont.SystemFontOfSize(12.5f),
            TextColor = NSColor.SecondaryLabel,
        };
        var notesScroll = new NSScrollView
        {
            DocumentView = notesView,
            DrawsBackground = false,
            HasVerticalScroller = true,
            BorderType = NSBorderType.NoBorder,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        notesScroll.HeightAnchor.ConstraintEqualTo(220).Active = true;

        var notesCard = new WinStyle.Card();
        var notesStack = WinStyle.VStack(8, notesTitle, notesScroll);
        notesCard.AddSubview(notesStack);
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            notesStack.LeadingAnchor.ConstraintEqualTo(notesCard.LeadingAnchor, 20),
            notesStack.TrailingAnchor.ConstraintEqualTo(notesCard.TrailingAnchor, -20),
            notesStack.TopAnchor.ConstraintEqualTo(notesCard.TopAnchor, 16),
            notesStack.BottomAnchor.ConstraintEqualTo(notesCard.BottomAnchor, -16),
            notesScroll.WidthAnchor.ConstraintEqualTo(notesStack.WidthAnchor),
        });

        void SyncUpdate()
        {
            statusLabel.StringValue = updateVm.StatusText;
            checkBtn.Enabled = updateVm.CheckCommand.CanExecute(null);
            installBtn.Enabled = updateVm.InstallCommand.CanExecute(null);
            installBtn.Title = updateVm.IsReadyToRestart ? "打开已下载的安装镜像" : "下载并安装更新";
            notesView.Value = string.IsNullOrWhiteSpace(updateVm.Notes) ? "点击“检查更新”查看最新版本变更说明。" : updateVm.Notes;
        }

        updateVm.PropertyChanged += (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncUpdate);
        SyncUpdate();

        var license = WinStyle.Label("开源协议：GPL-3.0 · 第三方声明见仓库 THIRD-PARTY-NOTICES.md", 12, NSFontWeight.Regular, NSColor.TertiaryLabel);

        if (header is not null) AddSubview(header);
        AddSubview(updateCard);
        AddSubview(notesCard);
        AddSubview(license);

        var cons = new List<NSLayoutConstraint>
        {
            updateCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            updateCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -28),

            notesCard.TopAnchor.ConstraintEqualTo(updateCard.BottomAnchor, 12),
            notesCard.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
            notesCard.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -28),

            license.TopAnchor.ConstraintEqualTo(notesCard.BottomAnchor, 12),
            license.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28),
        };
        if (header is not null)
        {
            cons.Add(header.TopAnchor.ConstraintEqualTo(SafeAreaLayoutGuide.TopAnchor, 20));
            cons.Add(header.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 28));
            cons.Add(header.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor, -28));
            cons.Add(updateCard.TopAnchor.ConstraintEqualTo(header.BottomAnchor, 16));
        }
        else
        {
            cons.Add(updateCard.TopAnchor.ConstraintEqualTo(TopAnchor, 18));
        }
        NSLayoutConstraint.ActivateConstraints(cons.ToArray());
    }

    public override void ViewDidChangeEffectiveAppearance()
    {
        base.ViewDidChangeEffectiveAppearance();
        RefreshGround();
    }

    private void RefreshGround() => Palette.With(this, () =>
        Layer!.BackgroundColor = (_embedded ? NSColor.Clear : Palette.BgBase(this)).CGColor);
}
