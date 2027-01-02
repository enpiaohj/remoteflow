using System.Text.Json;
using RemoteFlow.Core.Tunnels;

namespace RemoteFlow.Infrastructure.Tunnels;

/// <summary>
/// 隧道定义保存在数据目录的 <c>tunnels.json</c>。内容不含秘密；不进数据库，
/// 因此不改变数据库结构版本，回退到旧版本不受影响。
/// </summary>
public sealed class JsonTunnelStore(string path) : ITunnelStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<TunnelDefinition>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(TunnelDefinition tunnel, CancellationToken cancellationToken = default)
        => ChangeAsync(list =>
        {
            var index = list.FindIndex(t => t.Id == tunnel.Id);
            if (index < 0)
            {
                list.Add(tunnel.Clone());
            }
            else
            {
                list[index] = tunnel.Clone();
            }
        }, cancellationToken);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        => ChangeAsync(list => list.RemoveAll(t => t.Id == id), cancellationToken);

    private async Task ChangeAsync(Action<List<TunnelDefinition>> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await ReadAsync(ct).ConfigureAwait(false);
            change(list);
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(list, Options), ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    // 文件损坏时抛出而不是当作空列表：当作空列表会在下一次保存时把原内容覆盖掉，
    // 已安装的服务就再也找不到对应的记录。
    private async Task<List<TunnelDefinition>> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<TunnelDefinition>>(text, Options) ?? [];
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"隧道配置文件无法读取：{path}。请修复或移走该文件后重试。", ex);
        }
    }
}
