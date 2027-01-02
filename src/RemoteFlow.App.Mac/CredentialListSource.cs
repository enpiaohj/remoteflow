using System.Collections.ObjectModel;
using System.Collections.Specialized;
using AppKit;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac;

/// <summary>
/// 凭据表：CredentialsPageViewModel.Items → NSTableView。按列渲染，对齐 Windows 版：
/// 名称（头像 + 名字）/ 类型（彩色徽章）/ 用户名（等宽）/ 保险库状态 / 引用 / 操作。
/// </summary>
public sealed class CredentialListSource : NSTableViewDelegate
{
    private const string RowViewId = "rf.cred.row";
    private const string NameCellId = "rf.cred.name";
    private const string TypeCellId = "rf.cred.type";
    private const string VaultCellId = "rf.cred.vault";
    private const string OpsCellId = "rf.cred.ops";
    private const string PlainCellId = "rf.cred.plain";
    private const string MonoCellId = "rf.cred.mono";

    private readonly NSTableView _table;
    private readonly ObservableCollection<CredentialItemViewModel> _items;
    private readonly Action<CredentialItemViewModel?>? _onSelect;
    private readonly Action<CredentialItemViewModel>? _onActivate;
    private readonly Action<CredentialItemViewModel>? _onDelete;
    private int _reloadQueued;
    private bool _disposed;

    public CredentialListSource(
        NSTableView table,
        ObservableCollection<CredentialItemViewModel> items,
        Action<CredentialItemViewModel?>? onSelect = null,
        Action<CredentialItemViewModel>? onActivate = null,
        Action<CredentialItemViewModel>? onDelete = null)
    {
        _table = table;
        _items = items;
        _onSelect = onSelect;
        _onActivate = onActivate;
        _onDelete = onDelete;
        _table.DataSource = new RowCount(this);
        _table.Delegate = this;
        _items.CollectionChanged += OnCollectionChanged;
        if (_onActivate is not null)
        {
            _table.DoubleClick += OnDoubleClick;
        }
        _table.ReloadData();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed || System.Threading.Interlocked.Exchange(ref _reloadQueued, 1) != 0)
        {
            return;
        }

        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            System.Threading.Interlocked.Exchange(ref _reloadQueued, 0);
            if (!_disposed)
            {
                _table.ReloadData();
            }
        });
    }

    private void OnDoubleClick(object? sender, EventArgs e)
    {
        var r = (int)_table.ClickedRow;
        if (r >= 0 && r < _items.Count)
        {
            _onActivate?.Invoke(_items[r]);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _items.CollectionChanged -= OnCollectionChanged;
            if (_onActivate is not null)
            {
                _table.DoubleClick -= OnDoubleClick;
            }
        }
        base.Dispose(disposing);
    }

    public override void SelectionDidChange(Foundation.NSNotification notification)
    {
        var row = (int)_table.SelectedRow;
        _onSelect?.Invoke(row >= 0 && row < _items.Count ? _items[row] : null);
    }

    public override NSTableRowView CoreGetRowView(NSTableView tableView, nint row)
    {
        if (tableView.MakeView(RowViewId, this) is WinStyle.SoftTableRowView reused)
        {
            return reused;
        }

        var rowView = new WinStyle.SoftTableRowView(insetX: 6, insetY: 1, cornerRadius: 6, drawBottomSeparator: true);
        rowView.Identifier = RowViewId;
        return rowView;
    }

    public override NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
    {
        var idx = (int)row;
        if (idx < 0 || idx >= _items.Count)
        {
            return new NSTableCellView();
        }

        var item = _items[idx];
        return (tableColumn?.Identifier ?? "name") switch
        {
            "type" => TypeBadge(tableView, item),
            "user" => Mono(tableView, item.Username),
            "vault" => VaultCell(tableView, item),
            "usage" => Plain(tableView, item.UsageDisplay, item.UsageCount == 0 ? NSColor.TertiaryLabel : NSColor.SecondaryLabel),
            "ops" => OpsCell(tableView, item),
            _ => NameCell(tableView, item),
        };
    }

    /// <summary>名称列：头像（按类型区分）+ 名称。彩色身份图标自带渐变底和投影，
    /// 直接铺满头像位；没有对应图标时回落 SF Symbol + 染色圆底。</summary>
    private NSView NameCell(NSTableView tableView, CredentialItemViewModel item)
    {
        var cell = tableView.MakeView(NameCellId, this) as NameCellView;
        if (cell is null)
        {
            cell = new NameCellView { Identifier = NameCellId };
        }
        cell.Bind(item);
        return cell;
    }

    /// <summary>类型列：彩色胶囊徽章（与协议色系一致，便于扫读）。</summary>
    private NSView TypeBadge(NSTableView tableView, CredentialItemViewModel item)
    {
        var cell = tableView.MakeView(TypeCellId, this) as TypeBadgeCellView;
        if (cell is null)
        {
            cell = new TypeBadgeCellView { Identifier = TypeCellId };
        }
        cell.Bind(item);
        return cell;
    }

    /// <summary>保险库列：锁图标 + 「已保存密码 / 未保存密码」。只说有无，绝不显示内容。</summary>
    private NSView VaultCell(NSTableView tableView, CredentialItemViewModel item)
    {
        var cell = tableView.MakeView(VaultCellId, this) as VaultCellView;
        if (cell is null)
        {
            cell = new VaultCellView { Identifier = VaultCellId };
        }
        cell.Bind(item);
        return cell;
    }

    /// <summary>操作列：编辑 / 删除。</summary>
    private NSView OpsCell(NSTableView tableView, CredentialItemViewModel item)
    {
        var cell = tableView.MakeView(OpsCellId, this) as OpsCellView;
        if (cell is null)
        {
            cell = new OpsCellView(
                () => { if (cell!.BoundItem is { } it) _onActivate?.Invoke(it); },
                () => { if (cell!.BoundItem is { } it) _onDelete?.Invoke(it); })
            {
                Identifier = OpsCellId,
            };
        }
        cell.BoundItem = item;
        return cell;
    }

    private NSView Plain(NSTableView tableView, string text, NSColor color)
    {
        var cell = tableView.MakeView(PlainCellId, this) as NSTableCellView;
        if (cell is null)
        {
            var l = Lbl(11, color);
            cell = new NSTableCellView { Identifier = PlainCellId };
            cell.AddSubview(l);
            cell.TextField = l;
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                l.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor),
                l.TrailingAnchor.ConstraintEqualTo(cell.TrailingAnchor, -6),
                l.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            });
        }
        cell.TextField!.StringValue = text;
        cell.TextField.TextColor = color;
        return cell;
    }

    private NSView Mono(NSTableView tableView, string text)
    {
        var cell = tableView.MakeView(MonoCellId, this) as NSTableCellView;
        if (cell is null)
        {
            var l = Lbl(11, NSColor.SecondaryLabel);
            l.Font = NSFont.MonospacedSystemFont(11, NSFontWeight.Regular);
            cell = new NSTableCellView { Identifier = MonoCellId };
            cell.AddSubview(l);
            cell.TextField = l;
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                l.LeadingAnchor.ConstraintEqualTo(cell.LeadingAnchor),
                l.TrailingAnchor.ConstraintEqualTo(cell.TrailingAnchor, -6),
                l.CenterYAnchor.ConstraintEqualTo(cell.CenterYAnchor),
            });
        }
        cell.TextField!.StringValue = text;
        return cell;
    }

    private sealed class NameCellView : NSTableCellView
    {
        private readonly NSImageView _identityImage;
        private readonly RoundFill _fallbackBg;
        private readonly NSImageView _fallbackGlyph;
        private readonly NSTextField _name;

        public NameCellView()
        {
            _identityImage = new NSImageView
            {
                ImageScaling = NSImageScale.ProportionallyUpOrDown,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            _fallbackBg = new RoundFill(NSColor.SystemGray.ColorWithAlphaComponent(0.16f));
            _fallbackGlyph = new NSImageView
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
                SymbolConfiguration = NSImageSymbolConfiguration.Create(13, NSFontWeight.Regular),
            };
            _fallbackBg.AddSubview(_fallbackGlyph);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _fallbackGlyph.CenterXAnchor.ConstraintEqualTo(_fallbackBg.CenterXAnchor),
                _fallbackGlyph.CenterYAnchor.ConstraintEqualTo(_fallbackBg.CenterYAnchor),
            });

            _name = Lbl(13, NSColor.Label);
            AddSubview(_identityImage);
            AddSubview(_fallbackBg);
            AddSubview(_name);
            TextField = _name;

            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _identityImage.WidthAnchor.ConstraintEqualTo(28),
                _identityImage.HeightAnchor.ConstraintEqualTo(28),
                _identityImage.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 4),
                _identityImage.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),

                _fallbackBg.WidthAnchor.ConstraintEqualTo(28),
                _fallbackBg.HeightAnchor.ConstraintEqualTo(28),
                _fallbackBg.LeadingAnchor.ConstraintEqualTo(LeadingAnchor, 4),
                _fallbackBg.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),

                _name.LeadingAnchor.ConstraintEqualTo(_identityImage.TrailingAnchor, 10),
                _name.TrailingAnchor.ConstraintEqualTo(TrailingAnchor, -6),
                _name.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
        }

        public void Bind(CredentialItemViewModel item)
        {
            if (IdentityIconCatalog.Get(item.TypeIconKey) is { } identityIcon)
            {
                _identityImage.Image = identityIcon;
                _identityImage.Hidden = false;
                _fallbackBg.Hidden = true;
            }
            else
            {
                var tint = TypeTint(item);
                _fallbackBg.SetFill(tint.ColorWithAlphaComponent(0.16f));
                _fallbackGlyph.Image = NSImage.GetSystemSymbol(TypeSymbol(item), null);
                _fallbackGlyph.ContentTintColor = tint;
                _identityImage.Hidden = true;
                _fallbackBg.Hidden = false;
            }

            _name.StringValue = item.Name;
            _name.ToolTip = string.IsNullOrEmpty(item.Description) ? item.Name : item.Description;
        }
    }

    private sealed class TypeBadgeCellView : NSTableCellView
    {
        private readonly RoundFill _pill;
        private readonly NSTextField _text;

        public TypeBadgeCellView()
        {
            _pill = new RoundFill(NSColor.SystemGray.ColorWithAlphaComponent(0.14f), 5);
            _text = Lbl(11, NSColor.SystemGray);
            _pill.AddSubview(_text);
            AddSubview(_pill);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                _text.LeadingAnchor.ConstraintEqualTo(_pill.LeadingAnchor, 8),
                _text.TrailingAnchor.ConstraintEqualTo(_pill.TrailingAnchor, -8),
                _text.CenterYAnchor.ConstraintEqualTo(_pill.CenterYAnchor),
                _pill.HeightAnchor.ConstraintEqualTo(20),
                _pill.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                _pill.TrailingAnchor.ConstraintLessThanOrEqualTo(TrailingAnchor, -6),
                _pill.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
        }

        public void Bind(CredentialItemViewModel item)
        {
            var tint = TypeTint(item);
            _pill.SetFill(tint.ColorWithAlphaComponent(0.14f));
            _text.TextColor = tint;
            _text.StringValue = item.TypeName;
        }
    }

    private sealed class VaultCellView : NSTableCellView
    {
        private readonly NSImageView _lockIcon;
        private readonly NSTextField _text;

        public VaultCellView()
        {
            _lockIcon = new NSImageView
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
                SymbolConfiguration = NSImageSymbolConfiguration.Create(11, NSFontWeight.Regular),
            };
            _text = Lbl(11, NSColor.SecondaryLabel);
            var row = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 5,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            row.AddArrangedSubview(_lockIcon);
            row.AddArrangedSubview(_text);
            AddSubview(row);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                row.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                row.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
        }

        public void Bind(CredentialItemViewModel item)
        {
            _lockIcon.Image = NSImage.GetSystemSymbol(item.HasSecret ? "lock.fill" : "lock.open", null);
            _lockIcon.ContentTintColor = item.HasSecret ? NSColor.SystemGreen : NSColor.SystemOrange;
            _text.StringValue = item.SecretStateDisplay;
        }
    }

    private sealed class OpsCellView : NSTableCellView
    {
        public CredentialItemViewModel? BoundItem { get; set; }

        public OpsCellView(Action onEdit, Action onDelete)
        {
            var edit = IconBtn("pencil", "编辑凭据", onEdit);
            var del = IconBtn("trash", "删除凭据", onDelete);
            del.ContentTintColor = NSColor.SystemRed;

            var row = new NSStackView
            {
                Orientation = NSUserInterfaceLayoutOrientation.Horizontal,
                Alignment = NSLayoutAttribute.CenterY,
                Spacing = 2,
                TranslatesAutoresizingMaskIntoConstraints = false,
            };
            row.AddArrangedSubview(edit);
            row.AddArrangedSubview(del);
            AddSubview(row);
            NSLayoutConstraint.ActivateConstraints(new[]
            {
                row.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
                row.CenterYAnchor.ConstraintEqualTo(CenterYAnchor),
            });
        }
    }

    private static NSButton IconBtn(string symbol, string tip, Action onClick)
    {
        var b = NSButton.CreateButton(string.Empty, () => onClick());
        b.TranslatesAutoresizingMaskIntoConstraints = false;
        b.Bordered = false;
        b.ToolTip = tip;
        b.Image = NSImage.GetSystemSymbol(symbol, null);
        b.ContentTintColor = NSColor.SecondaryLabel;
        b.SymbolConfiguration = NSImageSymbolConfiguration.Create(12, NSFontWeight.Regular);
        b.WidthAnchor.ConstraintEqualTo(26).Active = true;
        b.HeightAnchor.ConstraintEqualTo(24).Active = true;
        return b;
    }

    private static NSColor TypeTint(CredentialItemViewModel item) => item.TypeAccentBrushKey switch
    {
        "Protocol.Rdp" => NSColor.SystemBlue,
        "Protocol.Ssh" => NSColor.SystemGreen,
        "Protocol.Vnc" => NSColor.SystemPurple,
        _ => NSColor.SystemGray,
    };

    private static string TypeSymbol(CredentialItemViewModel item) => item.TypeAccentBrushKey switch
    {
        "Protocol.Ssh" => "apple.terminal",
        "Protocol.Vnc" => "key",
        _ => "person",
    };

    /// <summary>圆角/圆形纯色底，跟随明暗重刷。</summary>
    private sealed class RoundFill : NSView
    {
        private NSColor _fill;
        private readonly nfloat? _radius;

        public RoundFill(NSColor fill, nfloat radius = default)
        {
            _fill = fill;
            _radius = radius > 0 ? radius : null;
            WantsLayer = true;
            TranslatesAutoresizingMaskIntoConstraints = false;
            Refresh();
        }

        public void SetFill(NSColor fill)
        {
            _fill = fill;
            Refresh();
        }

        public override void SetFrameSize(CoreGraphics.CGSize newSize)
        {
            base.SetFrameSize(newSize);
            Layer!.CornerRadius = _radius ?? (newSize.Height / 2);
        }

        public override void ViewDidChangeEffectiveAppearance()
        {
            base.ViewDidChangeEffectiveAppearance();
            Refresh();
        }

        private void Refresh()
        {
            var prev = NSAppearance.CurrentAppearance;
            NSAppearance.CurrentAppearance = EffectiveAppearance;
            Layer!.BackgroundColor = _fill.CGColor;
            NSAppearance.CurrentAppearance = prev;
        }
    }

    private static NSTextField Lbl(nfloat size, NSColor color) => new()
    {
        Bordered = false,
        Editable = false,
        Selectable = false,
        DrawsBackground = false,
        Font = NSFont.SystemFontOfSize(size),
        TextColor = color,
        LineBreakMode = NSLineBreakMode.TruncatingTail,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private sealed class RowCount : NSTableViewDataSource
    {
        private readonly CredentialListSource _o;
        public RowCount(CredentialListSource o) => _o = o;
        public override nint GetRowCount(NSTableView tableView) => _o._items.Count;
    }
}
