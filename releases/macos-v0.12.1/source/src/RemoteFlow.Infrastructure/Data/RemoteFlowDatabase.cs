using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace RemoteFlow.Infrastructure.Data;

/// <summary>
/// SQLite 数据库访问入口。负责连接创建与 Schema 版本迁移。
/// <para>
/// 稳定性设计：
/// <list type="bullet">
///   <item>启用 WAL 日志模式，异常退出后数据库仍可恢复。</item>
///   <item>Schema 通过 <c>user_version</c> 做版本化迁移，升级路径可追溯。</item>
///   <item>迁移在事务中执行，失败则整体回滚，不留半迁移状态。</item>
/// </list>
/// </para>
/// </summary>
public sealed class RemoteFlowDatabase
{
    /// <summary>当前 Schema 版本。新增迁移时递增，并在 <see cref="Migrations"/> 中追加脚本。</summary>
    public const int CurrentSchemaVersion = 8;

    private readonly string _connectionString;
    private readonly ILogger<RemoteFlowDatabase> _logger;

    public string DatabasePath { get; }

    public RemoteFlowDatabase(string databasePath, ILogger<RemoteFlowDatabase> logger)
    {
        DatabasePath = databasePath;
        _logger = logger;

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // 不用共享缓存：它与 WAL 混用时会产生不受 busy_timeout 控制的「表已锁定」，
            // 并让读取被写事务挡住；独立缓存下 WAL 的读取不受写入影响。
            Cache = SqliteCacheMode.Private,
            Pooling = true
        }.ToString();
    }

    /// <summary>打开一个已配置好的连接。调用方负责释放。</summary>
    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var pragma = connection.CreateCommand();
        // WAL：提升并发读写能力，并让非正常退出后的数据库保持可恢复。
        // foreign_keys：确保 connection_tags 等关联表的级联约束真正生效。
        // busy_timeout 放最前：后面的 journal_mode 在数据库被占用时也能按它等待。
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();

        return connection;
    }

    /// <summary>
    /// 初始化数据库并执行必要的 Schema 迁移。应用启动时调用一次。
    /// <para>
    /// 上一个实例被强制结束（崩溃、任务管理器结束进程）时，可能残留仍在校验点的
    /// WAL / SHM 文件，导致新进程首次打开短暂拿不到锁、报 <c>SQLITE_BUSY</c> /
    /// <c>SQLITE_IOERR</c>。此处带退避重试，让数据库在非正常退出后仍能恢复启动
    /// （产品设计文档 §14.2）；重试仍失败才明确报错。
    /// </para>
    /// </summary>
    public void Initialize() => Initialize(verifyIntegrity: false);

    /// <param name="verifyIntegrity">上次异常退出时传 true：做一次快速完整性检查。</param>
    public void Initialize(bool verifyIntegrity)
    {
        using var connection = OpenConnectionWithRetry();

        if (verifyIntegrity)
        {
            VerifyIntegrity(connection);
        }

        var currentVersion = GetSchemaVersion(connection);
        if (currentVersion > CurrentSchemaVersion)
        {
            // 数据库来自更高版本的 RemoteFlow。继续使用可能损坏数据，必须明确失败。
            throw new InvalidOperationException(
                $"数据库 Schema 版本为 {currentVersion}，高于当前程序支持的 {CurrentSchemaVersion}。" +
                "请升级 RemoteFlow 后再打开该数据库。");
        }

        if (currentVersion == CurrentSchemaVersion)
        {
            _logger.LogInformation("数据库 Schema 已是最新版本 {Version}", currentVersion);
            EnsureAdditiveColumns(connection);
            return;
        }

        _logger.LogInformation("开始迁移数据库 Schema：{From} → {To}", currentVersion, CurrentSchemaVersion);

        // 已有数据的库在迁移前留一份副本；迁移本身有事务回滚，副本用于「迁移成功但结果不对」时退回。
        if (currentVersion > 0 && CreateBackup(connection, $"schema{currentVersion}") is null)
        {
            throw new InvalidOperationException(
                "迁移数据库前未能创建备份（请检查磁盘空间与目录权限），已中止迁移，原数据库未改动。");
        }

        using var transaction = connection.BeginTransaction();
        try
        {
            for (var version = currentVersion + 1; version <= CurrentSchemaVersion; version++)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = Migrations[version];
                command.ExecuteNonQuery();

                _logger.LogInformation("已应用 Schema 迁移 v{Version}", version);
            }

            using var versionCommand = connection.CreateCommand();
            versionCommand.Transaction = transaction;
            // PRAGMA 不支持参数化，此处的值来自编译期常量，无注入风险。
            versionCommand.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
            versionCommand.ExecuteNonQuery();

            transaction.Commit();
            _logger.LogInformation("数据库 Schema 迁移完成，当前版本 {Version}", CurrentSchemaVersion);
        }
        catch (Exception ex)
        {
            transaction.Rollback();
            _logger.LogError(ex, "数据库 Schema 迁移失败，已回滚");
            throw;
        }

        EnsureAdditiveColumns(connection);
    }

    /// <summary>
    /// 补齐「旧版本可以安全忽略」的列：带默认值、旧版本按列名读写时用不到。
    /// <para>
    /// 这类改动<b>刻意不提升 <c>user_version</c></b>：旧版本见到更高的版本号会拒绝启动，
    /// 为一个展示用的字段让用户退不回上一版不值得。会改变既有数据含义的改动仍必须走版本化迁移。
    /// </para>
    /// </summary>
    private void EnsureAdditiveColumns(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('connection_history') WHERE name = 'session_kind';";
        if (Convert.ToInt32(check.ExecuteScalar()) == 0)
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE connection_history ADD COLUMN session_kind INTEGER NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
            _logger.LogInformation("已为连接历史补充会话种类列");
        }

        // 按连接查询 / 计数历史用。索引对旧版本透明，同样不提升 user_version。
        using var index = connection.CreateCommand();
        index.CommandText =
            "CREATE INDEX IF NOT EXISTS idx_history_connection ON connection_history(connection_id, started_at DESC);";
        index.ExecuteNonQuery();
    }

    // ── 备份与完整性 ──────────────────────────────────────────────

    private const string BackupPrefix = "remoteflow-";
    private const int MigrationBackupsToKeep = 3;

    /// <summary>自动备份所在目录。</summary>
    public string BackupDirectory => Path.Combine(Path.GetDirectoryName(DatabasePath) ?? string.Empty, "db-backups");

    /// <summary>完整性检查发现问题时的说明；null 表示未检查或检查通过。</summary>
    public string? IntegrityIssue { get; private set; }

    /// <summary>
    /// 快速完整性检查。发现问题只<b>保留一份副本并记录</b>，绝不删除或重建数据库——
    /// 损坏的库里往往大部分数据仍可恢复。
    /// </summary>
    private void VerifyIntegrity(SqliteConnection connection)
    {
        string result;
        try
        {
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA quick_check(1);";
            result = Convert.ToString(check.ExecuteScalar()) ?? string.Empty;
        }
        catch (SqliteException ex)
        {
            result = ex.Message;
        }

        if (string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("数据库完整性检查通过");
            return;
        }

        var copy = CopyDatabaseFile("damaged");
        _logger.LogError("数据库完整性检查未通过：{Result}；已保留副本：{Copy}", result, copy ?? "（复制失败）");
        IntegrityIssue = result;
    }

    /// <summary>用 SQLite 在线备份接口生成一致的副本；失败返回 null。迁移备份只保留最近几份。</summary>
    internal string? CreateBackup(SqliteConnection source, string label)
    {
        try
        {
            var path = NextBackupPath(label);
            using (var target = new SqliteConnection(
                       new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                target.Open();
                source.BackupDatabase(target);
            }

            _logger.LogInformation("已备份数据库：{Path}", path);
            Prune("schema", MigrationBackupsToKeep);
            return path;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "备份数据库失败");
            return null;
        }
    }

    /// <summary>损坏的库未必能走备份接口，直接复制文件（连同 WAL）。</summary>
    private string? CopyDatabaseFile(string label)
    {
        try
        {
            var path = NextBackupPath(label);
            File.Copy(DatabasePath, path);
            if (File.Exists(DatabasePath + "-wal"))
            {
                File.Copy(DatabasePath + "-wal", path + "-wal");
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "复制损坏的数据库失败");
            return null;
        }
    }

    private string NextBackupPath(string label)
    {
        Directory.CreateDirectory(BackupDirectory);
        var stem = $"{BackupPrefix}{label}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var path = Path.Combine(BackupDirectory, stem + ".db");
        for (var i = 2; File.Exists(path); i++)
        {
            path = Path.Combine(BackupDirectory, $"{stem}-{i}.db");
        }

        return path;
    }

    /// <summary>只清理本类按指定标签生成的备份。</summary>
    private void Prune(string labelPrefix, int keep)
    {
        foreach (var old in new DirectoryInfo(BackupDirectory).GetFiles($"{BackupPrefix}{labelPrefix}*.db")
                     .OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep))
        {
            old.Delete();
        }
    }

    /// <summary>
    /// 带退避重试地打开连接。仅用于启动阶段，覆盖上一实例未完全释放锁的短暂窗口。
    /// </summary>
    private SqliteConnection OpenConnectionWithRetry()
    {
        // SQLITE_BUSY / SQLITE_LOCKED / SQLITE_IOERR / SQLITE_BUSY_RECOVERY / SQLITE_BUSY_SNAPSHOT
        var retryableCodes = new HashSet<int> { 5, 6, 10, 261, 517 };

        var delays = new[] { 150, 300, 600, 1200, 2400 };

        var triedShmRecovery = false;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return OpenConnection();
            }
            catch (SqliteException ex) when (retryableCodes.Contains(ex.SqliteErrorCode) && attempt < delays.Length)
            {
                _logger.LogWarning(
                    "打开数据库暂时失败（SQLite {Code}），{Delay}ms 后重试（第 {Attempt}/{Total} 次）",
                    ex.SqliteErrorCode, delays[attempt], attempt + 1, delays.Length);

                Thread.Sleep(delays[attempt]);
            }
            catch (SqliteException ex) when (retryableCodes.Contains(ex.SqliteErrorCode))
            {
                // 重试仍失败：多半是上一实例被强杀后留下的 -wal / -shm 与主库不一致
                // （常见于 SQLITE_IOERR）。若这两个文件当前<b>没有被任何进程占用</b>
                // （能独占打开即证明无人使用，也就没有另一个实例在跑），删掉让 SQLite
                // 从主库重新生成——已提交的数据都在主库里。只尝试一次。
                if (!triedShmRecovery && TryClearOrphanedWalFiles())
                {
                    triedShmRecovery = true;
                    _logger.LogWarning("已清理疑似残留的 -wal / -shm 文件，重新尝试打开数据库");
                    SqliteConnection.ClearAllPools();
                    continue;
                }

                throw new InvalidOperationException(
                    $"无法打开数据库：{DatabasePath}。" +
                    "可能有另一个 RemoteFlow 实例正在运行，或上一次异常退出后文件仍被锁定。" +
                    "请关闭所有 RemoteFlow 窗口后重试；若问题持续，重启系统或从备份恢复数据目录。", ex);
            }
        }
    }

    /// <summary>
    /// 尝试删除孤立的 <c>-wal</c> / <c>-shm</c> 文件。仅当二者都能被独占打开
    /// （即没有任何进程持有句柄）时才删除，避免误删正在使用中的日志。
    /// </summary>
    private bool TryClearOrphanedWalFiles()
    {
        var wal = DatabasePath + "-wal";
        var shm = DatabasePath + "-shm";

        try
        {
            foreach (var path in new[] { wal, shm })
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                // 能独占打开 = 无人占用；随即关闭再删。
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                }

                File.Delete(path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "清理 -wal / -shm 失败（文件可能仍被占用），放弃自动恢复");
            return false;
        }
    }

    private static int GetSchemaVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>版本号 → 迁移脚本。每个脚本必须可在事务中整体执行。</summary>
    private static readonly Dictionary<int, string> Migrations = new()
    {
        [1] = """
        CREATE TABLE connection_groups (
            id          TEXT PRIMARY KEY NOT NULL,
            name        TEXT NOT NULL,
            parent_id   TEXT NULL REFERENCES connection_groups(id) ON DELETE SET NULL,
            sort_order  INTEGER NOT NULL DEFAULT 0,
            icon        TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE credentials (
            id                TEXT PRIMARY KEY NOT NULL,
            name              TEXT NOT NULL,
            type              INTEGER NOT NULL,
            username          TEXT NOT NULL DEFAULT '',
            domain            TEXT NOT NULL DEFAULT '',
            secret_reference  TEXT NULL,
            key_reference     TEXT NULL,
            description       TEXT NOT NULL DEFAULT '',
            created_at        TEXT NOT NULL,
            updated_at        TEXT NOT NULL
        );

        CREATE TABLE connections (
            id                 TEXT PRIMARY KEY NOT NULL,
            name               TEXT NOT NULL,
            host               TEXT NOT NULL,
            port               INTEGER NOT NULL,
            protocol           INTEGER NOT NULL,
            group_id           TEXT NULL REFERENCES connection_groups(id) ON DELETE SET NULL,
            credential_id      TEXT NULL REFERENCES credentials(id) ON DELETE SET NULL,
            favorite           INTEGER NOT NULL DEFAULT 0,
            notes              TEXT NOT NULL DEFAULT '',
            created_at         TEXT NOT NULL,
            updated_at         TEXT NOT NULL,
            last_connected_at  TEXT NULL,
            options_json       TEXT NOT NULL DEFAULT '{}'
        );

        CREATE INDEX idx_connections_group ON connections(group_id);
        CREATE INDEX idx_connections_favorite ON connections(favorite);
        CREATE INDEX idx_connections_last_connected ON connections(last_connected_at);

        CREATE TABLE tags (
            id          TEXT PRIMARY KEY NOT NULL,
            name        TEXT NOT NULL,
            description TEXT NOT NULL DEFAULT '',
            color       TEXT NOT NULL DEFAULT '#0F6CBD'
        );

        CREATE TABLE connection_tags (
            connection_id TEXT NOT NULL REFERENCES connections(id) ON DELETE CASCADE,
            tag_id        TEXT NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
            PRIMARY KEY (connection_id, tag_id)
        );

        CREATE INDEX idx_connection_tags_tag ON connection_tags(tag_id);

        CREATE TABLE connection_history (
            id              TEXT PRIMARY KEY NOT NULL,
            connection_id   TEXT NOT NULL,
            connection_name TEXT NOT NULL,
            host            TEXT NOT NULL,
            protocol        INTEGER NOT NULL,
            started_at      TEXT NOT NULL,
            ended_at        TEXT NULL,
            result          INTEGER NOT NULL,
            error_code      INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX idx_history_started ON connection_history(started_at DESC);

        CREATE TABLE ssh_host_keys (
            host_key      TEXT PRIMARY KEY NOT NULL,
            key_algorithm TEXT NOT NULL,
            fingerprint   TEXT NOT NULL,
            trusted_at    TEXT NOT NULL
        );
        """,

        // v2：分组模型正式化。
        //  - connection_groups 增加 is_system 列，显式区分系统兜底分组。
        //  - 插入唯一系统分组「未分组」（固定 Id），新连接未指定分组时归入这里。
        //  - 默认用户分组「我的设备」的种子由服务层（GroupService.EnsureSeedAsync）首启补齐，
        //    不写死在迁移里；老用户升级也会新建「我的设备」，现有分组不动。
        [2] = """
        ALTER TABLE connection_groups ADD COLUMN is_system INTEGER NOT NULL DEFAULT 0;

        INSERT OR IGNORE INTO connection_groups (id, name, parent_id, sort_order, icon, is_system)
        VALUES ('00000000-0000-0000-0000-0000000000ff', '未分组', NULL, 2147483647, '', 1);
        """,

        // v3：默认分组与保护标记。语义约束（默认组至多一个、系统组保护）由服务层执行，
        // 迁移只加列；存量数据默认都不是默认组、不受保护。
        [3] = """
        ALTER TABLE connection_groups ADD COLUMN is_default INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE connection_groups ADD COLUMN is_protected INTEGER NOT NULL DEFAULT 0;
        """,

        // v4：Cloud Sync 本地表（协议设计 §2）。仅在启用云同步后写入；未登录用户这些表保持为空，
        // 不影响本地优先体验。Outbox 不存 Secret / 明文。
        [4] = """
        CREATE TABLE sync_outbox (
            id             TEXT PRIMARY KEY NOT NULL,
            entity_type    TEXT NOT NULL,
            entity_id      TEXT NOT NULL,
            operation_type INTEGER NOT NULL,
            operation_id   TEXT NOT NULL,
            base_version   INTEGER NOT NULL DEFAULT 0,
            sequence       INTEGER NOT NULL,
            created_at     TEXT NOT NULL,
            retry_count    INTEGER NOT NULL DEFAULT 0,
            next_retry_at  TEXT NULL,
            last_error     TEXT NOT NULL DEFAULT ''
        );

        CREATE UNIQUE INDEX idx_sync_outbox_entity ON sync_outbox(entity_type, entity_id);
        CREATE INDEX idx_sync_outbox_due ON sync_outbox(next_retry_at);

        CREATE TABLE sync_state (
            app_id                   TEXT PRIMARY KEY NOT NULL,
            cursor                   INTEGER NOT NULL DEFAULT 0,
            last_successful_sync_at  TEXT NULL,
            last_attempt_at          TEXT NULL,
            status                   TEXT NOT NULL DEFAULT 'Idle'
        );

        CREATE TABLE sync_entity_state (
            entity_type          TEXT NOT NULL,
            entity_id            TEXT NOT NULL,
            server_version       INTEGER NOT NULL DEFAULT 0,
            last_local_change_at TEXT NULL,
            conflict_state       INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (entity_type, entity_id)
        );

        CREATE TABLE sync_conflict (
            id                    TEXT PRIMARY KEY NOT NULL,
            entity_type           TEXT NOT NULL,
            entity_id             TEXT NOT NULL,
            local_ciphertext      BLOB NULL,
            local_nonce           BLOB NULL,
            local_key_version     INTEGER NOT NULL DEFAULT 0,
            local_schema_version  INTEGER NOT NULL DEFAULT 0,
            remote_ciphertext     BLOB NULL,
            remote_nonce          BLOB NULL,
            remote_version        INTEGER NOT NULL DEFAULT 0,
            remote_key_version    INTEGER NOT NULL DEFAULT 0,
            remote_schema_version INTEGER NOT NULL DEFAULT 0,
            remote_deleted        INTEGER NOT NULL DEFAULT 0,
            detected_at           TEXT NOT NULL,
            resolved_at           TEXT NULL,
            resolution            INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX idx_sync_conflict_open ON sync_conflict(resolved_at);
        """,

        // v5：sync_entity_state 增加 content_hash，用于崩溃后对账（业务写已提交但 Outbox 未入队时补登记）。
        [5] = """
        ALTER TABLE sync_entity_state ADD COLUMN content_hash TEXT NOT NULL DEFAULT '';
        """,

        // v6：设备类型（图标套系）。与协议正交的主视觉维度；
        // Unknown=0 为默认值，存量连接界面按协议推断显示，行为与升级前一致。
        [6] = """
        ALTER TABLE connections ADD COLUMN device_type INTEGER NOT NULL DEFAULT 0;
        """,

        // v7：组织图标与永久内置“我的设备”。具体选择哪个存量默认组升级为内置组，
        // 由 GroupService.EnsureSeedAsync 在启动时无损校正，避免迁移脚本改动实体 Id。
        [7] = """
        ALTER TABLE connection_groups ADD COLUMN is_built_in INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE tags ADD COLUMN icon TEXT NOT NULL DEFAULT 'TagIcon.Tag';
        """,

        // v8：VMware ESXi 资源来源。只存主机端点 / 凭据引用 / 证书指纹，虚拟机不落库（实时读取）。
        [8] = """
        CREATE TABLE vmware_sources (
            id            TEXT PRIMARY KEY NOT NULL,
            name          TEXT NOT NULL,
            host          TEXT NOT NULL,
            port          INTEGER NOT NULL DEFAULT 443,
            kind          INTEGER NOT NULL DEFAULT 0,
            credential_id TEXT NULL REFERENCES credentials(id) ON DELETE SET NULL,
            cert_pin      TEXT NOT NULL,
            sort_order    INTEGER NOT NULL DEFAULT 0,
            created_at    TEXT NOT NULL,
            updated_at    TEXT NOT NULL
        );
        """
    };
}
