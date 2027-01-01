using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteFlow.Application.Import;
using RemoteFlow.Core.Import;
using RemoteFlow.Presentation.Services;

namespace RemoteFlow.Presentation.ViewModels;

/// <summary>从其他远程连接配置导入：SSH 配置文件、.rdp 文件、远程桌面连接记录。先预览确认，再写入。</summary>
public sealed partial class SettingsPageViewModel
{
    private const string SshConfigFilter = "SSH 配置文件 (config;*.conf;*.config)|config;*.conf;*.config|所有文件 (*.*)|*.*";
    private const string RdpFileFilter = "远程桌面连接文件 (*.rdp)|*.rdp";

    /// <summary>预览里最多列出的连接数。</summary>
    private const int PreviewLimit = 12;

    /// <summary>外部配置文件的大小上限：正常的配置远小于它。</summary>
    private const long MaxSourceBytes = 1024 * 1024;

    private ConnectionImportService? _connectionImport;
    private IRdpHistorySource? _rdpHistory;

    public bool CanImportFromSources => _connectionImport is not null;

    public bool CanImportRdpHistory => _connectionImport is not null && _rdpHistory is not null;

    [RelayCommand]
    private Task ImportSshConfigAsync()
        => ImportFromFileAsync("导入 SSH 配置", SshConfigFilter, (_, text) => SshConfigParser.Parse(text));

    [RelayCommand]
    private Task ImportRdpFileAsync()
        => ImportFromFileAsync(
            "导入 .rdp 文件", RdpFileFilter,
            (path, text) => RdpFileParser.Parse(Path.GetFileNameWithoutExtension(path), text));

    [RelayCommand]
    private Task ImportRdpHistoryAsync()
        => _rdpHistory is null
            ? Task.CompletedTask
            : RunImportAsync("导入远程桌面连接记录", () => Task.FromResult(_rdpHistory.Read()));

    private async Task ImportFromFileAsync(string title, string filter, Func<string, string, ImportSource> parse)
    {
        if (_connectionImport is null || _dialogs.PickFileToOpen(title, filter) is not { } path)
        {
            return;
        }

        await RunImportAsync(title, async () =>
        {
            if (new FileInfo(path).Length > MaxSourceBytes)
            {
                return new ImportSource([], ["文件超过 1 MB，未读取。请确认选择的是配置文件。"]);
            }

            // 按字节顺序标记识别编码：mstsc 保存的 .rdp 通常是 UTF-16。
            return parse(path, await File.ReadAllTextAsync(path));
        });
    }

    private async Task RunImportAsync(string title, Func<Task<ImportSource>> read)
    {
        if (_connectionImport is null)
        {
            return;
        }

        IsBusy = true;
        ImportMessages.Clear();
        HasMessages = false;
        try
        {
            var plan = await _connectionImport.PlanAsync(await read());
            foreach (var message in plan.Warnings.Concat(plan.Skipped))
            {
                ImportMessages.Add(message);
            }

            HasMessages = ImportMessages.Count > 0;
            if (plan.ToImport.Count == 0)
            {
                var reason = ImportMessages.Count > 0 ? "\n\n" + string.Join('\n', ImportMessages.Take(PreviewLimit)) : string.Empty;
                await _dialogs.ShowMessageAsync(title, "没有可导入的新连接。" + reason);
                return;
            }

            var preview = string.Join('\n', plan.ToImport.Take(PreviewLimit).Select(c =>
                $"• {c.Name}（{c.Protocol.ToString().ToUpperInvariant()} {c.Host}:{c.Port}）"
                + (c.JumpName is null ? string.Empty : $"，经由 {c.JumpName}")));
            var more = plan.ToImport.Count > PreviewLimit ? $"\n……另有 {plan.ToImport.Count - PreviewLimit} 个" : string.Empty;
            var skipped = plan.Skipped.Count > 0 ? $"\n\n另有 {plan.Skipped.Count} 项已存在或重复，将跳过。" : string.Empty;
            if (!await _dialogs.ConfirmAsync(
                    title,
                    $"将导入 {plan.ToImport.Count} 个连接：\n\n{preview}{more}{skipped}\n\n不会导入任何密码；账户名能对应到唯一的已有凭据时自动关联。",
                    "导入"))
            {
                return;
            }

            var outcome = await _connectionImport.ApplyAsync(plan);
            foreach (var message in outcome.Messages)
            {
                ImportMessages.Add(message);
            }

            HasMessages = ImportMessages.Count > 0;
            StatusMessage = $"导入完成：新增 {outcome.Imported} 个连接。";
            DataChanged?.Invoke(this, EventArgs.Empty);
            await _dialogs.ShowMessageAsync(
                "导入完成",
                $"已导入 {outcome.Imported} 个连接。"
                + (outcome.Messages.Count > 0 ? "\n\n需要你处理的事项已写入对应连接的备注，并列在本页下方。" : string.Empty));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入外部连接配置失败");
            StatusMessage = "导入失败。";
            await _dialogs.ShowMessageAsync("导入失败", $"无法读取或写入：{ex.Message}", DialogKind.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
