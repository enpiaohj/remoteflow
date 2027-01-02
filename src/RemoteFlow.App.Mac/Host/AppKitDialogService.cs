using AppKit;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.FileTransfer;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Infrastructure.Settings;
using RemoteFlow.Presentation.Services;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.App.Mac.Host;

/// <summary>
/// <see cref="IDialogService"/> 与 <see cref="ITunnelDialogService"/> 的完整 AppKit 实现，
/// 与 Windows 版 <c>DialogService</c> 保持能力对齐。
/// </summary>
public sealed class AppKitDialogService : IDialogService, ITunnelDialogService
{
    private readonly ILogger<AppKitDialogService> _logger;
    private readonly ConnectionService _connections;
    private readonly DefaultGroupResolver _defaultGroup;
    private readonly ICredentialRepository _credentials;
    private readonly AppSettings _settings;

    public AppKitDialogService(
        ILogger<AppKitDialogService> logger,
        ConnectionService connections,
        DefaultGroupResolver defaultGroup,
        ICredentialRepository credentials,
        AppSettings settings)
    {
        _logger = logger;
        _connections = connections;
        _defaultGroup = defaultGroup;
        _credentials = credentials;
        _settings = settings;
    }

    public bool SupportsConnectionCredentialPrompt => true;

    public void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            NSWorkspace.SharedWorkspace.OpenUrl(new NSUrl(uri.AbsoluteUri)));
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "确定", bool isDanger = false)
    {
        var tcs = new TaskCompletionSource<bool>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var alert = new NSAlert
            {
                MessageText = title,
                InformativeText = message,
                AlertStyle = isDanger ? NSAlertStyle.Critical : NSAlertStyle.Informational,
            };
            alert.AddButton(confirmText);
            alert.AddButton("取消");
            tcs.SetResult(alert.RunModal() == (nint)NSAlertButtonReturn.First);
        });
        return tcs.Task;
    }

    public Task ShowMessageAsync(string title, string message, DialogKind kind = DialogKind.Info)
    {
        var tcs = new TaskCompletionSource();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            new NSAlert
            {
                MessageText = title,
                InformativeText = message,
                AlertStyle = kind switch
                {
                    DialogKind.Error => NSAlertStyle.Critical,
                    DialogKind.Warning => NSAlertStyle.Warning,
                    _ => NSAlertStyle.Informational,
                },
            }.RunModal();
            tcs.SetResult();
        });
        return tcs.Task;
    }

    public Task CopyToClipboardAsync(string text)
    {
        var tcs = new TaskCompletionSource();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var pb = NSPasteboard.GeneralPasteboard;
            pb.ClearContents();
            pb.WriteObjects([(NSString)(text ?? string.Empty)]);
            tcs.SetResult();
        });
        return tcs.Task;
    }

    public Task<bool> ConfirmHostKeyAsync(SshHostKeyVerificationContext context)
    {
        var changed = context.IsMismatch;
        var title = changed ? "主机密钥已变化" : "首次连接：确认主机密钥";
        var body = changed
            ? $"{context.Host}:{context.Port} 的密钥指纹与此前记录不一致，可能存在中间人攻击。\n\n" +
              $"此前：{context.KnownFingerprint}\n本次：{context.Fingerprint}\n\n仍要信任并连接吗？"
            : $"{context.Host}:{context.Port}\n算法 {context.KeyAlgorithm}\n指纹 {context.Fingerprint}\n\n信任该主机并记录指纹？";
        return ConfirmAsync(title, body, changed ? "仍然信任" : "信任", isDanger: changed);
    }

    public async Task<ConnectionEditorResult?> EditConnectionAsync(
        ConnectionProfile? existing, ProtocolType? preselectedProtocol = null)
    {
        var credentialList = await _credentials.GetAllAsync();
        var groups = await _connections.GetGroupsAsync();
        var tags = await _connections.GetTagsAsync();
        var defaultGroupId = existing is null ? await _defaultGroup.ResolveDefaultAsync() : (Guid?)null;

        var tcs = new TaskCompletionSource<ConnectionEditorResult?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            try
            {
                var vm = new ConnectionEditorViewModel(
                    existing, credentialList, groups, tags, _settings, defaultGroupId, preselectedProtocol);
                var sheet = new ConnectionEditorSheet(vm, async () =>
                {
                    var latest = await ManageTagsAsync();
                    vm.RefreshAvailableTags(latest);
                });
                tcs.SetResult(sheet.Run());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "连接编辑器打开失败");
                tcs.SetResult(null);
            }
        });
        return await tcs.Task;
    }

    public Task<CredentialEditorResult?> EditCredentialAsync(Credential? existing)
    {
        var tcs = new TaskCompletionSource<CredentialEditorResult?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            try
            {
                var vm = new CredentialEditorViewModel(existing);
                var sheet = new CredentialEditorSheet(vm);
                tcs.SetResult(sheet.Run());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "凭据编辑器打开失败");
                tcs.SetResult(null);
            }
        });
        return tcs.Task;
    }

    public Task<GroupEditorResult?> EditGroupAsync(GroupEditorPrompt prompt)
    {
        var tcs = new TaskCompletionSource<GroupEditorResult?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var input = new NSTextField(new CGRect(0, 0, 260, 24))
            {
                StringValue = prompt.InitialName,
                PlaceholderString = "分组名称",
            };
            var iconKeys = GroupIconCatalog.CustomOptions;
            var iconPopup = new NSPopUpButton(new CGRect(0, 0, 260, 26), pullsDown: false);
            var selectedIdx = 0;
            for (var i = 0; i < iconKeys.Count; i++)
            {
                iconPopup.AddItem(iconKeys[i].Name);
                if (string.Equals(iconKeys[i].Key, prompt.InitialIcon, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = i;
                }
            }
            if (iconKeys.Count > 0) iconPopup.SelectItem(selectedIdx);

            var grid = NSGridView.Create(new NSView[][]
            {
                new NSView[] { Label("名称"), input },
                new NSView[] { Label("图标"), iconPopup },
            });
            grid.RowSpacing = 8;
            grid.ColumnSpacing = 10;
            grid.SetFrameSize(new CGSize(340, 64));

            var alert = new NSAlert
            {
                MessageText = prompt.Title,
                InformativeText = prompt.ParentName is { Length: > 0 } p ? $"上级分组：{p}" : string.Empty,
                AccessoryView = grid,
            };
            alert.AddButton("保存");
            alert.AddButton("取消");
            alert.Window.InitialFirstResponder = input;

            if (alert.RunModal() != (nint)NSAlertButtonReturn.First || string.IsNullOrWhiteSpace(input.StringValue))
            {
                tcs.SetResult(null);
                return;
            }

            var chosenIcon = iconKeys.Count > 0 && iconPopup.IndexOfSelectedItem >= 0
                ? iconKeys[(int)iconPopup.IndexOfSelectedItem].Key
                : GroupIconCatalog.DefaultCustomKey;
            tcs.SetResult(new GroupEditorResult(input.StringValue.Trim(), chosenIcon));
        });
        return tcs.Task;
    }

    public Task<string?> EditGroupNameAsync(GroupNamePrompt prompt)
    {
        var tcs = new TaskCompletionSource<string?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var input = new NSTextField(new CGRect(0, 0, 260, 24))
            {
                StringValue = prompt.InitialName,
            };
            var alert = new NSAlert
            {
                MessageText = prompt.Title,
                InformativeText = prompt.ParentName is { Length: > 0 } p ? $"上级分组：{p}" : string.Empty,
                AccessoryView = input,
            };
            alert.AddButton("确定");
            alert.AddButton("取消");
            alert.Window.InitialFirstResponder = input;
            var name = alert.RunModal() == (nint)NSAlertButtonReturn.First ? input.StringValue.Trim() : null;
            tcs.SetResult(string.IsNullOrEmpty(name) ? null : name);
        });
        return tcs.Task;
    }

    public Task<DefaultGroupOption?> PickDefaultGroupAsync(
        string deletedDefaultName, IReadOnlyList<DefaultGroupOption> options)
    {
        var tcs = new TaskCompletionSource<DefaultGroupOption?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            if (options.Count == 0)
            {
                tcs.SetResult(null);
                return;
            }

            var popup = new NSPopUpButton(new CGRect(0, 0, 260, 26), pullsDown: false);
            foreach (var o in options)
            {
                popup.AddItem(o.Name);
            }
            popup.SelectItem(0);

            var alert = new NSAlert
            {
                MessageText = "选择新的默认分组",
                InformativeText = $"“{deletedDefaultName}”是当前默认新建连接分组，删除后新连接将进入所选分组。",
                AccessoryView = popup,
            };
            alert.AddButton("确定");
            alert.AddButton("取消");
            tcs.SetResult(alert.RunModal() == (nint)NSAlertButtonReturn.First
                ? options[(int)popup.IndexOfSelectedItem]
                : null);
        });
        return tcs.Task;
    }

    public Task<TagEditorResult?> EditTagAsync(TagEditorPrompt prompt)
    {
        var tcs = new TaskCompletionSource<TagEditorResult?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var name = new NSTextField(new CGRect(0, 0, 280, 24)) { StringValue = prompt.InitialName };
            var desc = new NSTextField(new CGRect(0, 0, 280, 24)) { StringValue = prompt.InitialDescription };
            var well = new NSColorWell(new CGRect(0, 0, 44, 24))
            {
                Color = ColorFromHex(prompt.InitialColor) ?? NSColor.SystemBlue,
            };

            var grid = NSGridView.Create(new NSView[][]
            {
                new NSView[] { Label("名称"), name },
                new NSView[] { Label("颜色"), well },
                new NSView[] { Label("描述"), desc },
            });
            grid.RowSpacing = 8;
            grid.ColumnSpacing = 10;
            grid.SetFrameSize(new CGSize(340, 96));

            var alert = new NSAlert { MessageText = prompt.Title, AccessoryView = grid };
            alert.AddButton("保存");
            alert.AddButton("取消");
            alert.Window.InitialFirstResponder = name;

            if (alert.RunModal() != (nint)NSAlertButtonReturn.First || string.IsNullOrWhiteSpace(name.StringValue))
            {
                tcs.SetResult(null);
                return;
            }

            tcs.SetResult(new TagEditorResult(
                name.StringValue.Trim(),
                HexFromColor(well.Color),
                desc.StringValue.Trim(),
                prompt.InitialIcon));
        });
        return tcs.Task;
    }

    public async Task<IReadOnlyList<Tag>> ManageTagsAsync()
    {
        var initial = await _connections.GetTagsAsync();
        var tcs = new TaskCompletionSource();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            try
            {
                var vm = new TagManagerViewModel(_connections, this, initial);
                new TagManagerSheet(vm).Run();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "标签管理器打开失败");
            }

            tcs.SetResult();
        });
        await tcs.Task;
        return await _connections.GetTagsAsync();
    }

    public Task<string?> PromptPasswordAsync(string title, string message, bool confirm)
    {
        var tcs = new TaskCompletionSource<string?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var pw = new NSSecureTextField(new CGRect(0, 0, 280, 24));
            NSView accessory = pw;

            NSSecureTextField? confirmPw = null;
            if (confirm)
            {
                confirmPw = new NSSecureTextField(new CGRect(0, 0, 280, 24));
                var grid = NSGridView.Create(new NSView[][]
                {
                    new NSView[] { Label("口令"), pw },
                    new NSView[] { Label("确认"), confirmPw },
                });
                grid.RowSpacing = 8;
                grid.ColumnSpacing = 10;
                grid.SetFrameSize(new CGSize(340, 64));
                accessory = grid;
            }

            var alert = new NSAlert { MessageText = title, InformativeText = message, AccessoryView = accessory };
            alert.AddButton("确定");
            alert.AddButton("取消");
            alert.Window.InitialFirstResponder = pw;

            if (alert.RunModal() != (nint)NSAlertButtonReturn.First)
            {
                tcs.SetResult(null);
                return;
            }

            if (confirmPw is not null && pw.StringValue != confirmPw.StringValue)
            {
                new NSAlert { MessageText = "两次输入不一致", AlertStyle = NSAlertStyle.Warning }.RunModal();
                tcs.SetResult(null);
                return;
            }

            tcs.SetResult(pw.StringValue);
        });
        return tcs.Task;
    }

    public Task<ConnectionCredentialInput?> PromptConnectionCredentialAsync(ConnectionCredentialRequest request)
    {
        var tcs = new TaskCompletionSource<ConnectionCredentialInput?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var rows = new List<NSView[]>();
            var userField = new NSTextField(new CGRect(0, 0, 280, 24))
            {
                StringValue = request.DefaultUsername ?? string.Empty,
                Editable = request.Requirement.NeedsUsername,
            };
            rows.Add([Label("用户名"), userField]);

            var domainField = new NSTextField(new CGRect(0, 0, 280, 24)) { PlaceholderString = "可选" };
            rows.Add([Label("域"), domainField]);

            var pwField = new NSSecureTextField(new CGRect(0, 0, 280, 24));
            rows.Add([Label("密码"), pwField]);

            var rememberBox = new NSButton(new CGRect(0, 0, 280, 20)) { Title = "记住此连接的登录凭据" };
            rememberBox.SetButtonType(NSButtonType.Switch);
            rememberBox.State = request.AllowRemember ? NSCellStateValue.On : NSCellStateValue.Off;
            if (request.AllowRemember)
            {
                rows.Add([new NSView(), rememberBox]);
            }

            var grid = NSGridView.Create(rows.ToArray());
            grid.RowSpacing = 8;
            grid.ColumnSpacing = 10;
            grid.SetFrameSize(new CGSize(360, rows.Count * 32));

            var alert = new NSAlert
            {
                MessageText = $"连接到 {request.ConnectionName}",
                InformativeText = $"目标：{request.Target}",
                AccessoryView = grid,
            };
            alert.AddButton("连接");
            alert.AddButton("取消");
            alert.Window.InitialFirstResponder = userField.Editable && string.IsNullOrEmpty(userField.StringValue) ? userField : pwField;

            if (alert.RunModal() != (nint)NSAlertButtonReturn.First)
            {
                tcs.SetResult(null);
                return;
            }

            tcs.SetResult(new ConnectionCredentialInput(
                userField.StringValue.Trim(),
                domainField.StringValue.Trim(),
                pwField.StringValue,
                request.AllowRemember && rememberBox.State == NSCellStateValue.On));
        });
        return tcs.Task;
    }

    public Task<string?> PromptTextAsync(string title, string label, string initialText = "")
    {
        var tcs = new TaskCompletionSource<string?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var input = new NSTextField(new CGRect(0, 0, 280, 24)) { StringValue = initialText };
            var alert = new NSAlert
            {
                MessageText = title,
                InformativeText = label,
                AccessoryView = input,
            };
            alert.AddButton("确定");
            alert.AddButton("取消");
            alert.Window.InitialFirstResponder = input;
            tcs.SetResult(alert.RunModal() == (nint)NSAlertButtonReturn.First ? input.StringValue : null);
        });
        return tcs.Task;
    }

    public async Task<T> RunWithProgressAsync<T>(
        string title,
        string initialMessage,
        Func<Action<string>, CancellationToken, Task<T>> work)
    {
        using var cts = new CancellationTokenSource();
        NSPanel? panel = null;
        NSTextField? statusLabel = null;

        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            panel = new NSPanel(
                new CGRect(0, 0, 420, 128),
                NSWindowStyle.Titled,
                NSBackingStore.Buffered,
                false)
            {
                Title = title,
                Level = NSWindowLevel.Floating,
            };

            var spinner = new NSProgressIndicator(new CGRect(20, 68, 22, 22))
            {
                Style = NSProgressIndicatorStyle.Spinning,
                Indeterminate = true,
            };
            spinner.StartAnimation(null);

            statusLabel = new NSTextField(new CGRect(52, 56, 348, 40))
            {
                StringValue = initialMessage,
                Bordered = false,
                Editable = false,
                Selectable = false,
                DrawsBackground = false,
                LineBreakMode = NSLineBreakMode.ByWordWrapping,
                Font = NSFont.SystemFontOfSize(13),
            };

            var cancelBtn = NSButton.CreateButton("取消", () => cts.Cancel());
            cancelBtn.BezelStyle = NSBezelStyle.Rounded;
            cancelBtn.Frame = new CGRect(326, 14, 74, 28);

            panel.ContentView!.AddSubview(spinner);
            panel.ContentView.AddSubview(statusLabel);
            panel.ContentView.AddSubview(cancelBtn);
            panel.Center();
            panel.MakeKeyAndOrderFront(null);
        });

        try
        {
            return await work(msg =>
            {
                NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                {
                    if (statusLabel is not null) statusLabel.StringValue = msg;
                });
            }, cts.Token);
        }
        finally
        {
            NSApplication.SharedApplication.InvokeOnMainThread(() =>
            {
                panel?.OrderOut(null);
                panel?.Close();
            });
        }
    }

    public Task<int?> ConfirmDeployAccelerationAsync(string title, string message, int defaultPort, string confirmText = "部署并启动")
    {
        var tcs = new TaskCompletionSource<int?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var portField = new NSTextField(new CGRect(0, 0, 120, 24)) { StringValue = defaultPort.ToString() };
            var grid = NSGridView.Create(new NSView[][]
            {
                new NSView[] { Label("UDP 端口"), portField },
            });
            grid.ColumnSpacing = 10;
            grid.SetFrameSize(new CGSize(220, 28));

            var alert = new NSAlert
            {
                MessageText = title,
                InformativeText = message,
                AccessoryView = grid,
            };
            alert.AddButton(confirmText);
            alert.AddButton("取消");
            if (alert.RunModal() != (nint)NSAlertButtonReturn.First)
            {
                tcs.SetResult(null);
                return;
            }

            if (int.TryParse(portField.StringValue.Trim(), out var port) && port is >= 1 and <= 65535)
            {
                tcs.SetResult(port);
            }
            else
            {
                new NSAlert { MessageText = "端口无效", InformativeText = "请输入 1–65535 之间的端口。", AlertStyle = NSAlertStyle.Warning }.RunModal();
                tcs.SetResult(null);
            }
        });
        return tcs.Task;
    }

    public Task<ImportProxyNodeResult?> PromptImportProxyNodeAsync()
    {
        var tcs = new TaskCompletionSource<ImportProxyNodeResult?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var uriField = new NSTextField(new CGRect(0, 0, 360, 24))
            {
                PlaceholderString = "hysteria2://...",
            };
            var startNow = new NSButton(new CGRect(0, 0, 260, 20)) { Title = "导入后立即启动加速" };
            startNow.SetButtonType(NSButtonType.Switch);
            startNow.State = NSCellStateValue.On;

            var grid = NSGridView.Create(new NSView[][]
            {
                new NSView[] { Label("分享链接"), uriField },
                new NSView[] { new NSView(), startNow },
            });
            grid.RowSpacing = 8;
            grid.ColumnSpacing = 10;
            grid.SetFrameSize(new CGSize(430, 58));

            var alert = new NSAlert
            {
                MessageText = "导入代理节点",
                InformativeText = "粘贴标准 hysteria2:// 分享链接：",
                AccessoryView = grid,
            };
            alert.AddButton("导入");
            alert.AddButton("取消");
            alert.Window.InitialFirstResponder = uriField;

            if (alert.RunModal() != (nint)NSAlertButtonReturn.First || string.IsNullOrWhiteSpace(uriField.StringValue))
            {
                tcs.SetResult(null);
                return;
            }

            tcs.SetResult(new ImportProxyNodeResult(uriField.StringValue.Trim(), startNow.State == NSCellStateValue.On));
        });
        return tcs.Task;
    }

    public Task ManageProxyUsersAsync(ProxyUsersDialogViewModel viewModel)
    {
        var tcs = new TaskCompletionSource();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            try
            {
                var win = new NSPanel(
                    new CGRect(0, 0, 560, 420),
                    NSWindowStyle.Titled | NSWindowStyle.Closable,
                    NSBackingStore.Buffered,
                    false)
                {
                    Title = viewModel.ServerTitle,
                };

                var subtitle = new NSTextField(new CGRect(20, 374, 520, 22))
                {
                    StringValue = viewModel.Subtitle,
                    Bordered = false, Editable = false, DrawsBackground = false,
                    TextColor = NSColor.SecondaryLabel,
                    Font = NSFont.SystemFontOfSize(12),
                };

                var listView = new NSTextView(new CGRect(0, 0, 520, 250)) { Editable = false, Font = NSFont.UserFixedPitchFontOfSize(12) };
                var scroll = new NSScrollView(new CGRect(20, 108, 520, 256))
                {
                    DocumentView = listView,
                    HasVerticalScroller = true,
                    BorderType = NSBorderType.BezelBorder,
                };

                var closed = false;
                void Render()
                {
                    if (closed) return;
                    subtitle.StringValue = viewModel.Subtitle;
                    listView.Value = viewModel.Users.Count == 0
                        ? "（暂无用户或正在加载…）"
                        : string.Join("\n", viewModel.Users.Select(u =>
                            $"• {u.Name}  {(u.IsAdmin ? "[管理员]" : "")}  {u.OnlineText}"));
                }

                System.ComponentModel.PropertyChangedEventHandler onProp = (_, _) =>
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(Render);
                System.Collections.Specialized.NotifyCollectionChangedEventHandler onCol = (_, _) =>
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(Render);
                viewModel.PropertyChanged += onProp;
                viewModel.Users.CollectionChanged += onCol;

                var userInput = new NSTextField(new CGRect(20, 62, 260, 24)) { PlaceholderString = "新设备/用户名" };
                var addBtn = NSButton.CreateButton("添加用户", () =>
                {
                    viewModel.NewUserName = userInput.StringValue.Trim();
                    if (viewModel.AddUserCommand.CanExecute(null))
                    {
                        viewModel.AddUserCommand.Execute(null);
                        userInput.StringValue = string.Empty;
                    }
                });
                addBtn.Frame = new CGRect(290, 60, 96, 28);
                addBtn.BezelStyle = NSBezelStyle.Rounded;

                var refreshBtn = NSButton.CreateButton("刷新", () => _ = viewModel.LoadAsync());
                refreshBtn.Frame = new CGRect(394, 60, 68, 28);
                refreshBtn.BezelStyle = NSBezelStyle.Rounded;

                var closeBtn = NSButton.CreateButton("关闭", () => NSApplication.SharedApplication.StopModal());
                closeBtn.Frame = new CGRect(468, 16, 72, 28);
                closeBtn.BezelStyle = NSBezelStyle.Rounded;

                win.ContentView!.AddSubview(subtitle);
                win.ContentView.AddSubview(scroll);
                win.ContentView.AddSubview(userInput);
                win.ContentView.AddSubview(addBtn);
                win.ContentView.AddSubview(refreshBtn);
                win.ContentView.AddSubview(closeBtn);
                win.Center();

                _ = viewModel.LoadAsync();
                try
                {
                    RunModalPanel(win);
                }
                finally
                {
                    closed = true;
                    viewModel.PropertyChanged -= onProp;
                    viewModel.Users.CollectionChanged -= onCol;
                    viewModel.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "代理用户管理窗口异常");
            }
            tcs.TrySetResult();
        });
        return tcs.Task;
    }

    public Task<ConflictDecision> ResolveTransferConflictAsync(TransferConflict conflict, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<ConflictDecision>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var applyAll = new NSButton(new CGRect(0, 0, 260, 20)) { Title = "对后续所有同名冲突应用此选择" };
            applyAll.SetButtonType(NSButtonType.Switch);

            var alert = new NSAlert
            {
                MessageText = "目标已存在同名文件",
                InformativeText = $"文件：{conflict.Name}\n\n请选择处理方式：",
                AccessoryView = applyAll,
                AlertStyle = NSAlertStyle.Warning,
            };
            alert.AddButton("覆盖");
            alert.AddButton("跳过");
            alert.AddButton("保留两者");
            alert.AddButton("取消传输");

            var ret = alert.RunModal();
            var action = ret switch
            {
                (nint)NSAlertButtonReturn.First => ConflictAction.Overwrite,
                (nint)NSAlertButtonReturn.Second => ConflictAction.Skip,
                (nint)NSAlertButtonReturn.Third => ConflictAction.Rename,
                _ => ConflictAction.Cancel,
            };
            tcs.SetResult(new ConflictDecision(action, applyAll.State == NSCellStateValue.On));
        });
        return tcs.Task;
    }

    public Task<bool> EditVmwareSourceAsync(VmwareSourceEditorViewModel editor)
    {
        var tcs = new TaskCompletionSource<bool>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var saved = false;
            var closed = false;
            try
            {
                var win = new NSPanel(
                    new CGRect(0, 0, 480, 380),
                    NSWindowStyle.Titled | NSWindowStyle.Closable,
                    NSBackingStore.Buffered,
                    false)
                {
                    Title = editor.Title,
                };

                var nameField = new NSTextField(new CGRect(110, 326, 340, 24)) { StringValue = editor.Name };
                var hostField = new NSTextField(new CGRect(110, 290, 230, 24)) { StringValue = editor.Host };
                var portField = new NSTextField(new CGRect(350, 290, 100, 24)) { StringValue = editor.Port };

                var credPopup = new NSPopUpButton(new CGRect(110, 252, 340, 26), pullsDown: false);
                foreach (var c in editor.CredentialChoices) credPopup.AddItem(c.Label);
                var selIdx = editor.CredentialChoices.IndexOf(editor.SelectedCredential);
                if (selIdx >= 0) credPopup.SelectItem(selIdx);

                var userField = new NSTextField(new CGRect(110, 216, 340, 24)) { StringValue = editor.UserName, PlaceholderString = "administrator@vsphere.local / root" };
                var passField = new NSSecureTextField(new CGRect(110, 180, 340, 24)) { PlaceholderString = "密码（仅验证保存，不回填）" };

                var pinLabel = new NSTextField(new CGRect(110, 126, 340, 44))
                {
                    StringValue = string.IsNullOrEmpty(editor.CertPinDisplay) ? "尚未获取证书指纹" : editor.CertPinDisplay,
                    Bordered = false, Editable = false, Selectable = true, DrawsBackground = false,
                    Font = NSFont.UserFixedPitchFontOfSize(10.5f),
                    LineBreakMode = NSLineBreakMode.ByWordWrapping,
                };

                var fetchBtn = NSButton.CreateButton("获取证书指纹", () =>
                {
                    editor.Name = nameField.StringValue.Trim();
                    editor.Host = hostField.StringValue.Trim();
                    editor.Port = portField.StringValue.Trim();
                    editor.FetchPinCommand.Execute(null);
                });
                fetchBtn.Frame = new CGRect(110, 92, 124, 28);
                fetchBtn.BezelStyle = NSBezelStyle.Rounded;

                var statusLabel = new NSTextField(new CGRect(20, 54, 440, 32))
                {
                    StringValue = editor.StatusText,
                    Bordered = false, Editable = false, DrawsBackground = false,
                    Font = NSFont.SystemFontOfSize(11.5f),
                    TextColor = NSColor.SecondaryLabel,
                };

                var saveBtn = NSButton.CreateButton("验证并保存", () =>
                {
                    editor.Name = nameField.StringValue.Trim();
                    editor.Host = hostField.StringValue.Trim();
                    editor.Port = portField.StringValue.Trim();
                    if (credPopup.IndexOfSelectedItem >= 0)
                        editor.SelectedCredential = editor.CredentialChoices[(int)credPopup.IndexOfSelectedItem];
                    editor.UserName = userField.StringValue.Trim();
                    _ = editor.SaveAsync(passField.StringValue);
                });
                saveBtn.Frame = new CGRect(356, 16, 104, 28);
                saveBtn.BezelStyle = NSBezelStyle.Rounded;
                saveBtn.KeyEquivalent = "\r";

                var cancelBtn = NSButton.CreateButton("取消", () => NSApplication.SharedApplication.StopModal());
                cancelBtn.Frame = new CGRect(274, 16, 74, 28);
                cancelBtn.BezelStyle = NSBezelStyle.Rounded;

                void SyncUi()
                {
                    if (closed) return;
                    pinLabel.StringValue = string.IsNullOrEmpty(editor.CertPinDisplay) ? "尚未获取证书指纹" : editor.CertPinDisplay;
                    statusLabel.StringValue = editor.StatusText;
                    statusLabel.TextColor = editor.IsStatusError ? NSColor.SystemRed : NSColor.SecondaryLabel;
                    saveBtn.Enabled = editor.CanSaveNow;
                    fetchBtn.Enabled = !editor.IsBusy;
                }

                System.ComponentModel.PropertyChangedEventHandler onProp = (_, _) =>
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncUi);
                EventHandler onSaved = (_, _) => NSApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                {
                    if (closed) return;
                    saved = true;
                    NSApplication.SharedApplication.StopModal();
                });
                editor.PropertyChanged += onProp;
                editor.SaveCompleted += onSaved;
                SyncUi();

                var content = win.ContentView!;
                content.AddSubview(FixedLabel("名称", 20, 328, 82));
                content.AddSubview(nameField);
                content.AddSubview(FixedLabel("主机 / 端口", 20, 292, 82));
                content.AddSubview(hostField);
                content.AddSubview(portField);
                content.AddSubview(FixedLabel("凭据", 20, 254, 82));
                content.AddSubview(credPopup);
                content.AddSubview(FixedLabel("用户名", 20, 218, 82));
                content.AddSubview(userField);
                content.AddSubview(FixedLabel("密码", 20, 182, 82));
                content.AddSubview(passField);
                content.AddSubview(FixedLabel("证书指纹", 20, 148, 82));
                content.AddSubview(pinLabel);
                content.AddSubview(fetchBtn);
                content.AddSubview(statusLabel);
                content.AddSubview(cancelBtn);
                content.AddSubview(saveBtn);

                win.Center();
                try
                {
                    RunModalPanel(win);
                }
                finally
                {
                    closed = true;
                    editor.PropertyChanged -= onProp;
                    editor.SaveCompleted -= onSaved;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "VMware 数据源编辑窗口异常");
            }
            tcs.TrySetResult(saved);
        });
        return tcs.Task;
    }

    public Task ShowVmwareSnapshotsAsync(VmwareSnapshotManagerViewModel manager)
    {
        var tcs = new TaskCompletionSource();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var closed = false;
            try
            {
                var win = new NSPanel(
                    new CGRect(0, 0, 560, 420),
                    NSWindowStyle.Titled | NSWindowStyle.Closable,
                    NSBackingStore.Buffered,
                    false)
                {
                    Title = manager.Title,
                };

                var subtitle = new NSTextField(new CGRect(20, 378, 520, 20))
                {
                    StringValue = manager.Subtitle,
                    Bordered = false, Editable = false, DrawsBackground = false,
                    Font = NSFont.SystemFontOfSize(12),
                    TextColor = NSColor.SecondaryLabel,
                };

                var table = new NSTableView { HeaderView = null, RowHeight = 28 };
                table.AddColumn(new NSTableColumn("c") { Width = 500 });
                var src = new SimpleSnapshotTableSource(manager);
                table.DataSource = src;
                table.Delegate = src;
                var scroll = new NSScrollView(new CGRect(20, 134, 520, 236))
                {
                    DocumentView = table,
                    HasVerticalScroller = true,
                    BorderType = NSBorderType.BezelBorder,
                };

                var newName = new NSTextField(new CGRect(20, 92, 220, 24)) { PlaceholderString = "新快照名称" };
                var newDesc = new NSTextField(new CGRect(248, 92, 190, 24)) { PlaceholderString = "说明（可选）" };
                var createBtn = NSButton.CreateButton("创建快照", () =>
                {
                    manager.NewName = newName.StringValue.Trim();
                    manager.NewDescription = newDesc.StringValue.Trim();
                    if (manager.CreateCommand.CanExecute(null))
                    {
                        manager.CreateCommand.Execute(null);
                        newName.StringValue = string.Empty;
                        newDesc.StringValue = string.Empty;
                    }
                });
                createBtn.Frame = new CGRect(446, 90, 94, 28);
                createBtn.BezelStyle = NSBezelStyle.Rounded;

                var revertBtn = NSButton.CreateButton("恢复到选中快照", () => manager.RevertCommand.Execute(null));
                revertBtn.Frame = new CGRect(20, 52, 136, 28);
                revertBtn.BezelStyle = NSBezelStyle.Rounded;

                var removeBtn = NSButton.CreateButton("删除选中快照", () => manager.RemoveCommand.Execute(null));
                removeBtn.Frame = new CGRect(164, 52, 118, 28);
                removeBtn.BezelStyle = NSBezelStyle.Rounded;

                var statusLabel = new NSTextField(new CGRect(20, 18, 430, 22))
                {
                    StringValue = manager.StatusText,
                    Bordered = false, Editable = false, DrawsBackground = false,
                    Font = NSFont.SystemFontOfSize(11.5f),
                    TextColor = NSColor.SecondaryLabel,
                };

                var closeBtn = NSButton.CreateButton("关闭", () => NSApplication.SharedApplication.StopModal());
                closeBtn.Frame = new CGRect(466, 14, 74, 28);
                closeBtn.BezelStyle = NSBezelStyle.Rounded;

                void SyncUi()
                {
                    if (closed) return;
                    table.ReloadData();
                    statusLabel.StringValue = manager.StatusText;
                    statusLabel.TextColor = manager.IsStatusError ? NSColor.SystemRed : NSColor.SecondaryLabel;
                    revertBtn.Enabled = manager.RevertCommand.CanExecute(null);
                    removeBtn.Enabled = manager.RemoveCommand.CanExecute(null);
                    createBtn.Enabled = !manager.IsBusy;
                }

                System.ComponentModel.PropertyChangedEventHandler onProp = (_, _) =>
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncUi);
                System.Collections.Specialized.NotifyCollectionChangedEventHandler onCol = (_, _) =>
                    NSApplication.SharedApplication.BeginInvokeOnMainThread(SyncUi);
                manager.PropertyChanged += onProp;
                manager.Items.CollectionChanged += onCol;

                var content = win.ContentView!;
                content.AddSubview(subtitle);
                content.AddSubview(scroll);
                content.AddSubview(newName);
                content.AddSubview(newDesc);
                content.AddSubview(createBtn);
                content.AddSubview(revertBtn);
                content.AddSubview(removeBtn);
                content.AddSubview(statusLabel);
                content.AddSubview(closeBtn);

                _ = manager.LoadAsync();
                win.Center();
                try
                {
                    RunModalPanel(win);
                }
                finally
                {
                    closed = true;
                    manager.PropertyChanged -= onProp;
                    manager.Items.CollectionChanged -= onCol;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "VMware 快照管理窗口异常");
            }
            tcs.TrySetResult();
        });
        return tcs.Task;
    }

    public Task<MacStreamSetupResult?> PromptMacStreamSetupAsync(MacStreamSetupPrompt prompt)
    {
        var tcs = new TaskCompletionSource<MacStreamSetupResult?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var sshPopup = new NSPopUpButton(new CGRect(0, 0, 280, 26), pullsDown: false);
            var selectedIdx = 0;
            for (var i = 0; i < prompt.SshCandidates.Count; i++)
            {
                var c = prompt.SshCandidates[i];
                sshPopup.AddItem($"{c.Name} ({c.Host})");
                if (c.Id == prompt.PreselectedSshId) selectedIdx = i;
            }
            if (prompt.SshCandidates.Count > 0) sshPopup.SelectItem(selectedIdx);

            var portField = new NSTextField(new CGRect(0, 0, 120, 24)) { StringValue = prompt.DefaultPort.ToString() };
            var p2pCheck = new NSButton(new CGRect(0, 0, 280, 20)) { Title = "同时启用跨公网 P2P 对等直连" };
            p2pCheck.SetButtonType(NSButtonType.Switch);
            p2pCheck.State = prompt.DefaultIncludeP2p && prompt.IsCloudSignedIn ? NSCellStateValue.On : NSCellStateValue.Off;
            p2pCheck.Enabled = prompt.IsCloudSignedIn;

            var forceCheck = new NSButton(new CGRect(0, 0, 280, 20)) { Title = "重新编译并覆盖更新远端轻代理" };
            forceCheck.SetButtonType(NSButtonType.Switch);
            forceCheck.State = prompt.IsAlreadyDeployed ? NSCellStateValue.Off : NSCellStateValue.On;

            var cloudPwd = new NSSecureTextField(new CGRect(0, 0, 280, 24)) { PlaceholderString = "启用 P2P 时请输入 AppsCloud 密码" };

            var grid = NSGridView.Create(new NSView[][]
            {
                new NSView[] { Label("SSH 管理连接"), sshPopup },
                new NSView[] { Label("轻代理端口"), portField },
                new NSView[] { new NSView(), p2pCheck },
                new NSView[] { Label("云同步密码"), cloudPwd },
                new NSView[] { new NSView(), forceCheck },
            });
            grid.RowSpacing = 8;
            grid.ColumnSpacing = 10;
            grid.SetFrameSize(new CGSize(400, 160));

            var alert = new NSAlert
            {
                MessageText = $"启用 Mac 高速画面 · {prompt.ConnectionName}",
                InformativeText = $"目标主机：{prompt.Host}",
                AccessoryView = grid,
            };
            alert.AddButton("开始启用");
            alert.AddButton("取消");

            if (alert.RunModal() != (nint)NSAlertButtonReturn.First || prompt.SshCandidates.Count == 0)
            {
                tcs.SetResult(null);
                return;
            }

            var sshId = prompt.SshCandidates[Math.Max(0, (int)sshPopup.IndexOfSelectedItem)].Id;
            var port = int.TryParse(portField.StringValue.Trim(), out var p) && p is >= 1 and <= 65535 ? p : prompt.DefaultPort;
            tcs.SetResult(new MacStreamSetupResult(
                sshId,
                port,
                p2pCheck.State == NSCellStateValue.On,
                forceCheck.State == NSCellStateValue.On,
                string.IsNullOrEmpty(cloudPwd.StringValue) ? null : cloudPwd.StringValue));
        });
        return tcs.Task;
    }

    public Task<TunnelDefinition?> EditTunnelAsync(TunnelEditorViewModel editor)
    {
        var tcs = new TaskCompletionSource<TunnelDefinition?>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            TunnelDefinition? result = null;
            var win = new NSPanel(
                new CGRect(0, 0, 520, 360),
                NSWindowStyle.Titled | NSWindowStyle.Closable,
                NSBackingStore.Buffered,
                false)
            {
                Title = editor.Title,
            };

            var nameField = new NSTextField(new CGRect(110, 306, 386, 24)) { StringValue = editor.Name, PlaceholderString = "如：办公室反向隧道" };
            var relayPopup = new NSPopUpButton(new CGRect(110, 270, 386, 26), pullsDown: false);
            var selIdx = 0;
            for (var i = 0; i < editor.RelayOptions.Count; i++)
            {
                relayPopup.AddItem($"{editor.RelayOptions[i].Name} ({editor.RelayOptions[i].Hint})");
                if (editor.RelayOptions[i].Id == editor.SelectedRelay?.Id) selIdx = i;
            }
            if (editor.RelayOptions.Count > 0) relayPopup.SelectItem(selIdx);

            // 简洁的多行转发规则编辑器（每行：中转端口 > 内网主机:内网端口 | 说明）
            var forwardsView = new NSTextView(new CGRect(0, 0, 386, 150)) { Font = NSFont.UserFixedPitchFontOfSize(12) };
            forwardsView.Value = editor.Forwards.Count > 0
                ? string.Join("\n", editor.Forwards.Select(f =>
                    $"{f.ListenPortText}>{f.TargetHost}:{f.TargetPortText}" +
                    (string.IsNullOrWhiteSpace(f.Description) ? "" : $" | {f.Description}")))
                : "13389>127.0.0.1:3389 | 远程桌面";
            var scroll = new NSScrollView(new CGRect(110, 96, 386, 156))
            {
                DocumentView = forwardsView,
                HasVerticalScroller = true,
                BorderType = NSBorderType.BezelBorder,
            };

            var hint = new NSTextField(new CGRect(110, 62, 386, 28))
            {
                StringValue = "每行一条转发规则，格式：中转端口>内网地址:内网端口 | 可选说明",
                Bordered = false, Editable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(11),
                TextColor = NSColor.SecondaryLabel,
            };

            var errLabel = new NSTextField(new CGRect(20, 20, 310, 24))
            {
                StringValue = string.Empty,
                Bordered = false, Editable = false, DrawsBackground = false,
                Font = NSFont.SystemFontOfSize(11.5f),
                TextColor = NSColor.SystemRed,
            };

            var saveBtn = NSButton.CreateButton("保存", () =>
            {
                editor.Name = nameField.StringValue.Trim();
                editor.SelectedRelay = editor.RelayOptions.Count > 0 && relayPopup.IndexOfSelectedItem >= 0
                    ? editor.RelayOptions[(int)relayPopup.IndexOfSelectedItem]
                    : null;
                editor.Forwards.Clear();
                foreach (var rawLine in (forwardsView.Value ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = rawLine.Split('|', 2, StringSplitOptions.TrimEntries);
                    var desc = parts.Length > 1 ? parts[1] : string.Empty;
                    var map = parts[0].Split('>', 2, StringSplitOptions.TrimEntries);
                    if (map.Length != 2) continue;
                    var lastColon = map[1].LastIndexOf(':');
                    if (lastColon <= 0) continue;
                    var host = map[1][..lastColon].Trim('[', ']');
                    var targetPort = map[1][(lastColon + 1)..];
                    editor.Forwards.Add(new TunnelForwardRow(new TunnelForward
                    {
                        ListenPort = int.TryParse(map[0], out var lp) ? lp : 0,
                        TargetHost = host,
                        TargetPort = int.TryParse(targetPort, out var tp) ? tp : 0,
                        Description = desc,
                    }));
                }

                var built = editor.Build();
                if (built is null)
                {
                    errLabel.StringValue = editor.ValidationMessage;
                    return;
                }

                result = built;
                NSApplication.SharedApplication.StopModal();
            });
            saveBtn.Frame = new CGRect(422, 16, 74, 28);
            saveBtn.BezelStyle = NSBezelStyle.Rounded;
            saveBtn.KeyEquivalent = "\r";

            var cancelBtn = NSButton.CreateButton("取消", () => NSApplication.SharedApplication.StopModal());
            cancelBtn.Frame = new CGRect(340, 16, 74, 28);
            cancelBtn.BezelStyle = NSBezelStyle.Rounded;

            var content = win.ContentView!;
            content.AddSubview(FixedLabel("名称", 20, 308, 82));
            content.AddSubview(nameField);
            content.AddSubview(FixedLabel("中转服务器", 20, 272, 82));
            content.AddSubview(relayPopup);
            content.AddSubview(FixedLabel("端口映射", 20, 232, 82));
            content.AddSubview(scroll);
            content.AddSubview(hint);
            content.AddSubview(errLabel);
            content.AddSubview(cancelBtn);
            content.AddSubview(saveBtn);

            win.Center();
            try
            {
                RunModalPanel(win);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "反向隧道编辑窗口异常");
            }
            tcs.TrySetResult(result);
        });
        return tcs.Task;
    }

    public string? PickFileToOpen(string title, string filter)
    {
        string? result = null;
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var panel = NSOpenPanel.OpenPanel;
            panel.Title = title;
            panel.CanChooseFiles = true;
            panel.CanChooseDirectories = false;
            panel.AllowsMultipleSelection = false;
            if (panel.RunModal() == 1)
            {
                result = panel.Url?.Path;
            }
        });
        return result;
    }

    public IReadOnlyList<string> PickFilesToOpen(string title, string filter)
    {
        var results = new List<string>();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var panel = NSOpenPanel.OpenPanel;
            panel.Title = title;
            panel.CanChooseFiles = true;
            panel.CanChooseDirectories = false;
            panel.AllowsMultipleSelection = true;
            if (panel.RunModal() == 1 && panel.Urls is { Length: > 0 } urls)
            {
                foreach (var u in urls)
                {
                    if (!string.IsNullOrEmpty(u.Path)) results.Add(u.Path);
                }
            }
        });
        return results;
    }

    public string? PickFileToSave(string title, string filter, string defaultFileName)
    {
        string? result = null;
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var panel = NSSavePanel.SavePanel;
            panel.Title = title;
            panel.NameFieldStringValue = defaultFileName;
            if (panel.RunModal() == 1)
            {
                result = panel.Url?.Path;
            }
        });
        return result;
    }

    public string? PickFolder(string title)
    {
        string? result = null;
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            var panel = NSOpenPanel.OpenPanel;
            panel.Title = title;
            panel.CanChooseFiles = false;
            panel.CanChooseDirectories = true;
            panel.AllowsMultipleSelection = false;
            if (panel.RunModal() == 1)
            {
                result = panel.Url?.Path;
            }
        });
        return result;
    }

    public Task ShowConnectionTestAsync(ConnectionProfile profile)
    {
        var tcs = new TaskCompletionSource();
        NSApplication.SharedApplication.InvokeOnMainThread(() =>
        {
            try
            {
                new ConnectionTestWindow(profile).Run();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "测试连接对话框失败");
            }

            tcs.SetResult();
        });
        return tcs.Task;
    }

    private static NSTextField Label(string text) => new()
    {
        StringValue = text,
        Bordered = false,
        Editable = false,
        Selectable = false,
        DrawsBackground = false,
        Alignment = NSTextAlignment.Right,
        TextColor = NSColor.SecondaryLabel,
    };

    private static NSTextField FixedLabel(string text, nfloat x, nfloat y, nfloat w) => new(new CGRect(x, y, w, 20))
    {
        StringValue = text,
        Bordered = false,
        Editable = false,
        Selectable = false,
        DrawsBackground = false,
        Alignment = NSTextAlignment.Right,
        TextColor = NSColor.SecondaryLabel,
        Font = NSFont.SystemFontOfSize(12.5f),
    };

    private static NSColor? ColorFromHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex.TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v))
            return null;
        return NSColor.FromRgb(((v >> 16) & 0xFF) / 255f, ((v >> 8) & 0xFF) / 255f, (v & 0xFF) / 255f);
    }

    private static string HexFromColor(NSColor color)
    {
        var c = color.UsingColorSpace(NSColorSpace.SRGBColorSpace) ?? color;
        c.GetRgba(out var r, out var g, out var b, out _);
        return $"#{(int)Math.Round(r * 255):X2}{(int)Math.Round(g * 255):X2}{(int)Math.Round(b * 255):X2}";
    }

    /// <summary>运行可关闭的模态面板，监听标题栏红叉关闭以防 RunModalForWindow 永久卡死。</summary>
    private static void RunModalPanel(NSPanel win)
    {
        var closeObserver = NSNotificationCenter.DefaultCenter.AddObserver(
            NSWindow.WillCloseNotification,
            _ => NSApplication.SharedApplication.StopModal(),
            win);
        try
        {
            NSApplication.SharedApplication.RunModalForWindow(win);
        }
        finally
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(closeObserver);
            win.OrderOut(null);
        }
    }

    private sealed class SimpleSnapshotTableSource(VmwareSnapshotManagerViewModel manager) : NSTableViewDataSource, INSTableViewDelegate
    {
        private const string CellId = "rf.snap.cell";

        public override nint GetRowCount(NSTableView tableView) => manager.Items.Count;

        [Export("tableView:viewForTableColumn:row:")]
        public NSView GetViewForItem(NSTableView tableView, NSTableColumn? tableColumn, nint row)
        {
            var idx = (int)row;
            if (idx < 0 || idx >= manager.Items.Count)
            {
                return new NSTableCellView();
            }

            var item = manager.Items[idx];
            var cell = tableView.MakeView(CellId, this) as NSTableCellView;
            if (cell is null)
            {
                cell = new NSTableCellView { Identifier = CellId };
                var tf = new NSTextField(new CGRect(6, 4, 490, 20))
                {
                    Bordered = false, Editable = false, DrawsBackground = false,
                    Font = NSFont.SystemFontOfSize(12.5f),
                };
                cell.AddSubview(tf);
                cell.TextField = tf;
            }
            cell.TextField!.StringValue = $"{item.DisplayName}   ({item.CreatedText})";
            return cell;
        }

        [Export("tableViewSelectionDidChange:")]
        public void SelectionDidChange(NSNotification notification)
        {
            if (notification.Object is NSTableView tv && tv.SelectedRow >= 0 && tv.SelectedRow < manager.Items.Count)
                manager.SelectedItem = manager.Items[(int)tv.SelectedRow];
            else
                manager.SelectedItem = null;
        }
    }
}
