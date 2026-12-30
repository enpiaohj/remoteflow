using CommunityToolkit.Mvvm.Input;
using RemoteFlow.Core.Models;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>
/// 工作区里的「文件传输」Tab：不建立终端 / RDP 会话，直接对某台主机传文件。
/// 与 <see cref="SessionTabViewModel"/> 并列，但不是会话——不参与会话计数、全屏与工具条。
/// </summary>
public sealed partial class FileTransferTabViewModel : WorkspaceTabViewModel, IDisposable
{
    private readonly Func<FileTransferTabViewModel, Task> _closeCallback;

    public FileTransferTabViewModel(
        ConnectionProfile profile,
        FileTransferViewModel fileTransfer,
        Func<FileTransferTabViewModel, Task> closeCallback,
        RemoteFlow.Presentation.Services.IDialogService? dialogs = null,
        string? initialLocalDirectory = null,
        Action<string>? onLocalDirectoryChanged = null)
    {
        Profile = profile;
        FileTransfer = fileTransfer;
        LocalBrowser = new LocalFileBrowserViewModel(dialogs, initialLocalDirectory, onLocalDirectoryChanged);
        _closeCallback = closeCallback;
        Title = $"传输 · {profile.Name}";

        FileTransfer.TransferCompleted += OnTransferCompleted;
    }

    public ConnectionProfile Profile { get; }

    public FileTransferViewModel FileTransfer { get; }

    public LocalFileBrowserViewModel LocalBrowser { get; }

    /// <summary>一键上传：把左侧选中的本地文件/文件夹传到右侧当前远端目录。</summary>
    [RelayCommand]
    private void UploadSelectedToRemote()
    {
        if (!FileTransfer.CanUpload)
        {
            FileTransfer.NoticeMessage = "远端尚未就绪或当前位置不允许上传。";
            return;
        }

        var localPaths = LocalBrowser.SelectedPaths();
        if (localPaths.Count == 0)
        {
            LocalBrowser.NoticeMessage = "请先在左侧选择要上传的本地文件或文件夹。";
            return;
        }

        LocalBrowser.NoticeMessage = string.Empty;
        FileTransfer.EnqueueUploads(localPaths);
    }

    /// <summary>一键下载：把右侧选中的远端文件/文件夹下载到左侧当前本地目录。</summary>
    [RelayCommand]
    private void DownloadSelectedToLocal()
    {
        if (LocalBrowser.IsAtComputerRoot)
        {
            LocalBrowser.NoticeMessage = "请先在左侧进入一个具体的本地文件夹（如桌面或下载），再点击下载。";
            return;
        }

        FileTransfer.DownloadSelectedTo(LocalBrowser.CurrentPath);
    }

    private void OnTransferCompleted(RemoteFlow.Application.FileTransfer.TransferDirection direction, string targetDirectory)
    {
        if (direction == RemoteFlow.Application.FileTransfer.TransferDirection.Download
            && !LocalBrowser.IsAtComputerRoot
            && string.Equals(
                LocalBrowser.CurrentPath.TrimEnd('\\', '/'),
                targetDirectory.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
        {
            LocalBrowser.RefreshCommand.Execute(null);
        }
    }

    /// <summary>设备类型矢量图标资源键，与同一主机的会话 Tab 用同一套规则。</summary>
    public string DeviceIconKey =>
        (DeviceTypeCatalog.Resolve(Profile.DeviceType) ?? DeviceTypeCatalog.InferFromProtocol(Profile.Protocol)).IconResourceKey;

    public string TabToolTip => $"文件传输 · {Profile.Name} · {Profile.Host}";

    /// <summary>会话选择器第二行：主机 · 类型。与 <see cref="SessionTabViewModel.TabHostLine"/> 对称，便于两行并排展示。</summary>
    public string TabHostLine => $"{Profile.Host} · 文件传输";

    [RelayCommand]
    private Task CloseAsync() => _closeCallback(this);

    public void Dispose()
    {
        FileTransfer.TransferCompleted -= OnTransferCompleted;
        FileTransfer.Dispose();
    }
}
