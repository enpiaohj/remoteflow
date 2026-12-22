using System.Windows;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using RemoteFlow.Presentation.ViewModels;
using RemoteFlow.App.Views.Dialogs;
using RemoteFlow.Application.FileTransfer;
using RemoteFlow.Application.Services;
using RemoteFlow.Core.Abstractions;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Tunnels;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.App.Services;

/// <summary>
/// 对话框服务实现。所有交互统一切回 UI 线程执行，
/// 因此协议层可以在自己的后台线程上安全地请求用户确认。
/// </summary>
public sealed class DialogService(
    ConnectionService connections,
    DefaultGroupResolver defaultGroup,
    ICredentialRepository credentials,
    CredentialService credentialService,
    AppSettings settings,
    ILoggerFactory loggerFactory,
    RemoteFlow.Core.Models.IMacAddressResolver? macResolver = null) : IDialogService, IConnectionEditorDialogService, IConnectionSeedDialogService, ITunnelDialogService
{
    /// <summary>
    /// 连接编辑器里「新建凭据」：弹出凭据编辑框，确认后立即落库并返回。
    /// 落库失败（如名称为空等校验不过）给出提示并返回 null，不让编辑器处于半完成状态。
    /// </summary>
    private async Task<Credential?> CreateCredentialForEditorAsync()
    {
        var result = await EditCredentialAsync(null);
        if (result is null)
        {
            return null;
        }

        try
        {
            return await credentialService.CreateAsync(result.Credential, result.Password, result.PrivateKey);
        }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger<DialogService>().LogError(ex, "新建凭据失败");
            await ShowMessageAsync("无法新建凭据", ex.Message, DialogKind.Error);
            return null;
        }
    }

    /// <summary>取当前活动窗口作为对话框宿主，保证居中显示且正确模态。</summary>
    public Task<TunnelDefinition?> EditTunnelAsync(TunnelEditorViewModel editor)
    {
        var dialog = new TunnelEditorDialog(editor) { Owner = Owner };
        return Task.FromResult(dialog.ShowDialog() == true ? dialog.Result : null);
    }

    private static Window? Owner =>
        System.Windows.Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
        ?? System.Windows.Application.Current?.MainWindow;

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "确定", bool isDanger = false)
        => InvokeOnUiAsync(() => MessageDialog.ShowConfirm(Owner, title, message, confirmText, isDanger));

    public Task ShowMessageAsync(string title, string message, DialogKind kind = DialogKind.Info)
        => InvokeOnUiAsync(() =>
        {
            MessageDialog.ShowMessage(Owner, title, message, kind);
            return true;
        });

    public Task CopyToClipboardAsync(string text)
        => InvokeOnUiAsync(() =>
        {
            Clipboard.SetText(text ?? string.Empty);
            return true;
        });

    public Task<ConnectionEditorResult?> EditConnectionAsync(
        ConnectionProfile? existing,
        ProtocolType? preselectedProtocol = null)
        => EditConnectionCoreAsync(existing, preselectedProtocol, null);

    public Task<ConnectionEditorResult?> EditConnectionAsync(
        ConnectionProfile? existing,
        ProtocolType? preselectedProtocol,
        Guid defaultGroupId)
        => EditConnectionCoreAsync(existing, preselectedProtocol, defaultGroupId);

    public Task<ConnectionEditorResult?> EditConnectionAsync(ConnectionProfile? existing, ConnectionEditorSeed seed)
        => EditConnectionCoreAsync(existing, seed.Protocol, seed.GroupId, seed);

    private async Task<ConnectionEditorResult?> EditConnectionCoreAsync(
        ConnectionProfile? existing,
        ProtocolType? preselectedProtocol,
        Guid? defaultGroupId,
        ConnectionEditorSeed? seed = null)
    {
        // 编辑器需要凭据、分组、标签作为下拉数据源，先在后台取齐再开对话框。
        var credentialList = await credentials.GetAllAsync();
        var groups = await connections.GetGroupsAsync();
        var tags = await connections.GetTagsAsync();
        // 调用方指定分组时优先使用它；普通新建仍由 resolver 决定默认分组。
        var resolvedGroupId = existing is null
            ? defaultGroupId ?? await defaultGroup.ResolveDefaultAsync()
            : (Guid?)null;

        var jumpCandidates = await connections.GetAllAsync();

        return await InvokeOnUiAsync<ConnectionEditorResult?>(() =>
        {
            var viewModel = new ConnectionEditorViewModel(
                existing,
                credentialList,
                groups,
                tags,
                settings,
                resolvedGroupId,
                preselectedProtocol,
                seed,
                CreateCredentialForEditorAsync,
                jumpCandidates,
                macResolver is null ? null : host => macResolver.ResolveAsync(host));
            var dialog = new ConnectionEditorDialog(viewModel, ManageTagsAsync) { Owner = Owner };

            return dialog.ShowDialog() == true && dialog.Result is { } profile
                ? new ConnectionEditorResult(profile, dialog.ConnectImmediately)
                : null;
        });
    }

    public Task<CredentialEditorResult?> EditCredentialAsync(Credential? existing)
        => InvokeOnUiAsync<CredentialEditorResult?>(() =>
        {
            var viewModel = new CredentialEditorViewModel(existing);
            var dialog = new CredentialEditorDialog(viewModel) { Owner = Owner };

            return dialog.ShowDialog() == true && dialog.Result is { } credential
                ? new CredentialEditorResult(credential, dialog.Password, dialog.PrivateKey)
                : null;
        });

    public Task<bool> ConfirmHostKeyAsync(SshHostKeyVerificationContext context)
        => InvokeOnUiAsync(() => HostKeyDialog.Show(Owner, context));

    public Task<GroupEditorResult?> EditGroupAsync(GroupEditorPrompt prompt)
        => InvokeOnUiAsync(() => GroupEditorDialog.Prompt(Owner, prompt));

    public Task<bool> EditVmwareSourceAsync(VmwareSourceEditorViewModel editor)
        => InvokeOnUiAsync(() => VmwareSourceEditorDialog.Show(Owner, editor));

    public Task ShowVmwareSnapshotsAsync(VmwareSnapshotManagerViewModel manager)
        => InvokeOnUiAsync(() =>
        {
            VmwareSnapshotDialog.Show(Owner, manager);
            return true;
        });

    public Task<string?> EditGroupNameAsync(GroupNamePrompt prompt)
        => InvokeOnUiAsync(() => GroupNameDialog.Prompt(Owner, prompt));

    public Task<DefaultGroupOption?> PickDefaultGroupAsync(string deletedDefaultName, IReadOnlyList<DefaultGroupOption> options)
        => InvokeOnUiAsync(() => SelectDefaultGroupDialog.Pick(Owner, deletedDefaultName, options));

    public Task<TagEditorResult?> EditTagAsync(TagEditorPrompt prompt)
        => InvokeOnUiAsync(() => TagEditorDialog.Prompt(Owner, prompt));

    // 「关于」原为模态对话框（AboutDialog，经已删除的 ShowAboutAsync）；
    // 现与「使用指南」一并内嵌为工作区页面（NavigationPage.About / Help），不再走对话框。

    public Task ShowConnectionTestAsync(ConnectionProfile profile)
        => InvokeOnUiAsync(() =>
        {
            // 测试连接对话框内部自行驱动诊断：打开即自动测试，可取消 / 重新测试。
            var testService = new ConnectionTestService(loggerFactory.CreateLogger<ConnectionTestService>());
            var dialog = new TestConnectionDialog(profile, testService, loggerFactory.CreateLogger<TestConnectionDialog>())
            {
                Owner = Owner,
                WindowStartupLocation = Owner is null
                    ? WindowStartupLocation.CenterScreen
                    : WindowStartupLocation.CenterOwner
            };
            dialog.ShowDialog();
            return true;
        });

    public async Task<IReadOnlyList<Tag>> ManageTagsAsync()
    {
        var initialTags = await connections.GetTagsAsync();
        var viewModel = new TagManagerViewModel(connections, this, initialTags);

        await InvokeOnUiAsync(() =>
        {
            var dialog = new TagManagerDialog(viewModel) { Owner = Owner };
            dialog.ShowDialog();
            return true;
        });

        // 对话框内部每次增删改都已经落库，这里重新拉一遍作为唯一真相返回给调用方，
        // 不直接复用 viewModel.Tags——避免把展示层模型泄漏到调用方。
        return await connections.GetTagsAsync();
    }

    public Task<string?> PromptPasswordAsync(string title, string message, bool confirm)
        => InvokeOnUiAsync(() => PasswordPromptDialog.Prompt(Owner, title, message, confirm));

    public bool SupportsConnectionCredentialPrompt => true;

    public Task<ConnectionCredentialInput?> PromptConnectionCredentialAsync(ConnectionCredentialRequest request)
        => InvokeOnUiAsync(() => ConnectionCredentialDialog.Prompt(Owner, request));

    public string? PickFileToOpen(string title, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true
        };

        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public IReadOnlyList<string> PickFilesToOpen(string title, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true,
            Multiselect = true
        };

        return dialog.ShowDialog(Owner) == true ? dialog.FileNames : [];
    }

    public Task<string?> PromptTextAsync(string title, string label, string initialText = "")
        => InvokeOnUiAsync(() => TextPromptDialog.Prompt(Owner, title, label, initialText));

    public Task<int?> ConfirmDeployAccelerationAsync(string title, string message, int defaultPort, string confirmText = "部署并启动")
        => InvokeOnUiAsync(() => AccelerationDeployDialog.Confirm(Owner, title, message, defaultPort, confirmText));

    public Task<ImportProxyNodeResult?> PromptImportProxyNodeAsync()
        => InvokeOnUiAsync(() => ImportProxyNodeDialog.Prompt(Owner));

    public Task ManageProxyUsersAsync(ProxyUsersDialogViewModel viewModel)
        => InvokeOnUiAsync(() =>
        {
            ProxyUsersDialog.Show(Owner, viewModel);
            return true;
        });

    public Task<ConflictDecision> ResolveTransferConflictAsync(
        TransferConflict conflict, CancellationToken cancellationToken)
        => InvokeOnUiAsync(() => TransferConflictDialog.Ask(Owner, conflict, cancellationToken));

    public string? PickFileToSave(string title, string filter, string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            FileName = defaultFileName,
            OverwritePrompt = true
        };

        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };

        return dialog.ShowDialog(Owner) == true ? dialog.FolderName : null;
    }

    /// <summary>
    /// 在 UI 线程执行并返回结果。
    /// 已在 UI 线程时直接执行，避免为一次弹窗多绕一圈调度。
    /// </summary>
    private static Task<T> InvokeOnUiAsync<T>(Func<T> action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return Task.FromResult(action());
        }

        return dispatcher.InvokeAsync(action).Task;
    }
}
