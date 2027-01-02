using RemoteFlow.Application.FileTransfer;
using RemoteFlow.Core.Models;
using RemoteFlow.Core.Sessions;
using RemoteFlow.Presentation.ViewModels;

namespace RemoteFlow.Presentation.Services;

/// <summary>对话框类型，决定图标与强调色。</summary>
public enum DialogKind
{
    Info,
    Success,
    Warning,
    Error
}

/// <summary>
/// 对话框服务。让 ViewModel 无需引用任何 View 类型即可与用户交互。
/// </summary>
public interface IDialogService
{
    /// <summary>确认对话框。<paramref name="isDanger"/> 为 true 时确认按钮使用警示色。</summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "确定", bool isDanger = false);

    /// <summary>信息提示。</summary>
    Task ShowMessageAsync(string title, string message, DialogKind kind = DialogKind.Info);

    /// <summary>把文本写入系统剪贴板。</summary>
    Task CopyToClipboardAsync(string text);

    /// <summary>使用系统默认浏览器打开受信任的 HTTP/HTTPS 链接（网页注册、重置密码等）。</summary>
    void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
        {
            UseShellExecute = true,
        });
    }

    /// <summary>
    /// 新建或编辑连接。<paramref name="existing"/> 为 null 表示新建。
    /// <paramref name="preselectedProtocol"/> 在新建时预选协议（托盘「新建连接 → 协议」入口用），
    /// null 沿用默认 RDP。返回 null 表示用户取消。
    /// </summary>
    Task<ConnectionEditorResult?> EditConnectionAsync(ConnectionProfile? existing, ProtocolType? preselectedProtocol = null);

    /// <summary>新建或编辑凭据。返回 null 表示用户取消。</summary>
    Task<CredentialEditorResult?> EditCredentialAsync(Credential? existing);

    /// <summary>新建 / 编辑自定义分组（名称 + 图标）。返回 null 表示取消。</summary>
    Task<GroupEditorResult?> EditGroupAsync(GroupEditorPrompt prompt)
        => Task.FromResult<GroupEditorResult?>(null);

    /// <summary>
    /// 旧版仅名称分组对话框。保留给尚未迁移的平台调用；新代码使用 <see cref="EditGroupAsync"/>。
    /// </summary>
    Task<string?> EditGroupNameAsync(GroupNamePrompt prompt);

    /// <summary>从候选中单选一个新默认分组。返回 null 表示用户取消。</summary>
    Task<DefaultGroupOption?> PickDefaultGroupAsync(string deletedDefaultName, IReadOnlyList<DefaultGroupOption> options);

    /// <summary>新建 / 编辑单个标签（名称 / 颜色 / 描述）的小对话框。返回 null 表示取消。</summary>
    Task<TagEditorResult?> EditTagAsync(TagEditorPrompt prompt);

    /// <summary>
    /// 标签管理：列表形式新建 / 编辑 / 删除标签。对话框关闭后返回数据库里最新的标签列表，
    /// 供调用方刷新自己持有的标签选择状态。
    /// </summary>
    Task<IReadOnlyList<Tag>> ManageTagsAsync();

    /// <summary>
    /// SSH 主机密钥确认。首次连接询问是否信任；指纹变化时必须以强警告呈现。
    /// </summary>
    Task<bool> ConfirmHostKeyAsync(SshHostKeyVerificationContext context);

    /// <summary>
    /// 弹出口令输入框。<paramref name="confirm"/> 为 true 时要求两次输入一致
    /// （用于设置新口令）。返回 null 表示用户取消。
    /// </summary>
    Task<string?> PromptPasswordAsync(string title, string message, bool confirm);

    /// <summary>
    /// 平台是否提供「连接前输入账号 / 密码」的对话框。不提供的平台（macOS）沿用原有行为：
    /// 没有分配凭据就不补充，直接按原路径连接。带默认实现，测试替身无需改动。
    /// </summary>
    bool SupportsConnectionCredentialPrompt => false;

    /// <summary>连接前向用户索取账号 / 密码。取消返回 null（放弃本次连接）。</summary>
    Task<ConnectionCredentialInput?> PromptConnectionCredentialAsync(ConnectionCredentialRequest request)
        => Task.FromResult<ConnectionCredentialInput?>(null);

    /// <summary>选择要打开的文件，取消返回 null。</summary>
    string? PickFileToOpen(string title, string filter);

    /// <summary>选择保存路径，取消返回 null。</summary>
    string? PickFileToSave(string title, string filter, string defaultFileName);

    /// <summary>选择一个目录，取消返回 null。</summary>
    string? PickFolder(string title);

    /// <summary>
    /// 多选要打开的文件（文件传输上传用）。取消返回空列表。
    /// 带默认实现：尚未实现该能力的平台（macOS）与测试替身无需改动即可编译。
    /// </summary>
    IReadOnlyList<string> PickFilesToOpen(string title, string filter) => [];

    /// <summary>单行文本输入框（重命名 / 新建文件夹）。取消返回 null；未实现的平台恒返回 null。</summary>
    Task<string?> PromptTextAsync(string title, string label, string initialText = "")
        => Task.FromResult<string?>(null);

    /// <summary>
    /// 在执行耗时运维任务（部署 / 更新 / 接入 / 重启 / 卸载轻代理等）期间展示进度反馈窗口并支持取消；
    /// 未实现的平台与测试替身直接执行任务体。
    /// </summary>
    Task<T> RunWithProgressAsync<T>(
        string title,
        string initialMessage,
        Func<Action<string>, CancellationToken, Task<T>> work)
        => work(_ => { }, CancellationToken.None);

    /// <summary>部署网络加速服务的单一确认对话框（含可编辑 UDP 端口）。取消返回 null。</summary>
    Task<int?> ConfirmDeployAccelerationAsync(string title, string message, int defaultPort, string confirmText = "部署并启动")
        => Task.FromResult<int?>(null);

    /// <summary>粘贴导入标准 hysteria2:// 分享链接的对话框（带实时解析预览）。取消返回 null。</summary>
    Task<ImportProxyNodeResult?> PromptImportProxyNodeAsync()
        => Task.FromResult<ImportProxyNodeResult?>(null);

    /// <summary>远程代理多用户管理对话框，关闭后返回。</summary>
    Task ManageProxyUsersAsync(ProxyUsersDialogViewModel viewModel)
        => Task.CompletedTask;

    /// <summary>
    /// 文件传输遇到同名冲突时询问用户（覆盖 / 跳过 / 保留两者 / 取消，可「对全部应用」）。
    /// 未实现的平台保守地选「跳过」——绝不在用户没确认的情况下静默覆盖。
    /// </summary>
    Task<ConflictDecision> ResolveTransferConflictAsync(TransferConflict conflict, CancellationToken cancellationToken)
        => Task.FromResult(new ConflictDecision(ConflictAction.Skip));

    /// <summary>
    /// 添加 / 编辑 ESXi 主机或 vCenter 来源。保存成功返回 true。
    /// 带默认实现：尚未实现该能力的平台（macOS）与测试替身无需改动即可编译。
    /// </summary>
    Task<bool> EditVmwareSourceAsync(VmwareSourceEditorViewModel editor) => Task.FromResult(false);

    /// <summary>虚拟机快照管理对话框，关闭后返回。未实现的平台为空操作。</summary>
    Task ShowVmwareSnapshotsAsync(VmwareSnapshotManagerViewModel manager) => Task.CompletedTask;

    /// <summary>打开「启用高速画面」统一配置对话框。取消返回 null。</summary>
    Task<MacStreamSetupResult?> PromptMacStreamSetupAsync(MacStreamSetupPrompt prompt)
        => Task.FromResult<MacStreamSetupResult?>(null);

    /// <summary>
    /// 打开统一「测试连接」对话框：对 <paramref name="profile"/> 自动执行
    /// DNS → Ping → TCP 诊断，对话框关闭后返回。
    /// </summary>
    Task ShowConnectionTestAsync(ConnectionProfile profile);
}

/// <summary>
/// 连接编辑结果。
/// </summary>
public sealed record ConnectionEditorResult(ConnectionProfile Profile, bool ConnectImmediately);

/// <summary>分组编辑器上下文。图标键为空或非法时回退为文件夹。</summary>
public sealed record GroupEditorPrompt(
    string Title,
    string InitialName = "",
    string InitialIcon = GroupIconCatalog.DefaultCustomKey,
    string? ParentName = null);

/// <summary>分组编辑结果，名称已 Trim，图标键已规范化。</summary>
public sealed record GroupEditorResult(string Name, string Icon);

/// <summary>分组名输入对话框的上下文。</summary>
/// <param name="Title">对话框标题，如「新建分组」/「重命名分组」。</param>
/// <param name="InitialName">重命名时的原名；新建时为空。</param>
/// <param name="ParentName">上级分组名，用于副标题提示；根级时为 null。</param>
public sealed record GroupNamePrompt(string Title, string InitialName = "", string? ParentName = null);

/// <summary>可选作默认分组的候选项。</summary>
public sealed record DefaultGroupOption(Guid Id, string Name);

/// <summary>标签编辑对话框的上下文。</summary>
/// <param name="Title">对话框标题，如「新建标签」/「编辑标签」。</param>
/// <param name="InitialName">编辑时的原名称；新建时为空。</param>
/// <param name="InitialColor">初始颜色（#RRGGBB）；新建时给一个默认色。</param>
/// <param name="InitialDescription">初始描述；新建时为空。</param>
public sealed record TagEditorPrompt(
    string Title,
    string InitialName = "",
    string InitialColor = "#0F6CBD",
    string InitialDescription = "",
    string InitialIcon = TagIconCatalog.DefaultKey);

/// <summary>标签编辑结果，均已 Trim；图标键已规范化。</summary>
public sealed record TagEditorResult(
    string Name,
    string Color,
    string Description,
    string Icon = TagIconCatalog.DefaultKey);

/// <summary>导入网络代理节点对话框的返回结果。</summary>
public sealed record ImportProxyNodeResult(string ShareUri, bool StartImmediately);

/// <summary>「启用 Mac 高速画面」配置对话框的输入上下文。</summary>
public sealed record MacStreamSetupPrompt(
    string ConnectionName,
    string Host,
    IReadOnlyList<MacStreamSshCandidate> SshCandidates,
    Guid? PreselectedSshId,
    int DefaultPort,
    bool DefaultIncludeP2p,
    bool IsCloudSignedIn,
    bool IsAlreadyDeployed,
    bool IsSshExplicitlyUnlinked = false,
    string? EffectiveJumpHostDisplay = null);

/// <summary>可供选择的 SSH 管理连接项。</summary>
public sealed record MacStreamSshCandidate(
    Guid Id,
    string Name,
    string Host,
    string? JumpHostDisplay = null,
    bool IsLikelyMac = false);

/// <summary>「启用 Mac 高速画面」配置对话框的返回结果。</summary>
public sealed record MacStreamSetupResult(
    Guid SshProfileId,
    int Port,
    bool IncludeP2p,
    bool ForceDeployOrUpdate,
    string? CloudPassword);

/// <summary>
/// 凭据编辑结果。
/// <para>
/// <b>安全约束：</b><see cref="Password"/> / <see cref="PrivateKey"/> 为 null 表示
/// 「保持原值不变」，为空字符串表示「清除」。这样密码框留空即可安全地表示不修改，
/// 编辑已有凭据时无需把明文密码回填到界面上。
/// </para>
/// </summary>
public sealed record CredentialEditorResult(Credential Credential, string? Password, string? PrivateKey);
