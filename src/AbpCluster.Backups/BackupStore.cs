using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace AbpCluster.Backups;

/// <summary>
/// The backups' tables in plain SQL: the settings (one row), the runs and the download links. They live in
/// <see cref="BackupsOptions.Schema"/> and are made at first use where they aren't; a host whose tables are already there
/// (made by its own migrations, in the same shape) names that schema, and they're left as they are.
/// </summary>
public sealed class BackupStore(BackupsOptions options, IConfiguration configuration)
{
    private const string RunColumns = """
        "Id", "Trigger", "ScheduledFor", "RequestedBy", "State", "Destination", "Folder", "CreatedAt", "StartedAt", "FinishedAt",
        "Node", "Heartbeat", "DatabaseBytes", "Files", "FilesCopied", "Error", "Log", "DeletedAt"
        """;

    private readonly string _s = options.QuotedSchema;
    private readonly string? _connectionString = options.ConnectionStringFrom(configuration);
    private volatile bool _made;

    /// <summary>The tables, in the shape every host's must have.</summary>
    public static string CreateTablesSql(string quotedSchema) => $"""
        CREATE SCHEMA IF NOT EXISTS {quotedSchema};
        CREATE TABLE IF NOT EXISTS {quotedSchema}.backup_settings (
            "Id" integer PRIMARY KEY, "Enabled" boolean NOT NULL, "Times" varchar(400) NOT NULL, "KeepDays" integer NOT NULL,
            "Destination" varchar(64) NOT NULL, "UpdatedAt" timestamptz NOT NULL, "UpdatedBy" uuid NULL);
        CREATE TABLE IF NOT EXISTS {quotedSchema}.backup_runs (
            "Id" uuid PRIMARY KEY, "Trigger" varchar(16) NOT NULL, "ScheduledFor" timestamptz NULL, "RequestedBy" uuid NULL,
            "State" varchar(16) NOT NULL, "Destination" varchar(64) NOT NULL, "Folder" varchar(200) NULL, "CreatedAt" timestamptz NOT NULL,
            "StartedAt" timestamptz NULL, "FinishedAt" timestamptz NULL, "Node" varchar(200) NULL, "Heartbeat" timestamptz NULL,
            "DatabaseBytes" bigint NULL, "Files" integer NULL, "FilesCopied" integer NULL, "Error" text NULL, "Log" text NOT NULL,
            "DeletedAt" timestamptz NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_backup_runs_ScheduledFor" ON {quotedSchema}.backup_runs ("ScheduledFor");
        CREATE INDEX IF NOT EXISTS "IX_backup_runs_State_CreatedAt" ON {quotedSchema}.backup_runs ("State", "CreatedAt");
        CREATE TABLE IF NOT EXISTS {quotedSchema}.backup_downloads (
            "Id" uuid PRIMARY KEY, "TokenHash" varchar(64) NOT NULL, "RunId" uuid NOT NULL, "File" varchar(32) NOT NULL,
            "RequestedBy" uuid NOT NULL, "CreatedAt" timestamptz NOT NULL, "ExpiresAt" timestamptz NOT NULL, "UsedAt" timestamptz NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_backup_downloads_TokenHash" ON {quotedSchema}.backup_downloads ("TokenHash");
        """;

    /// <summary>The database backed up, which holds these tables: refused when the host names none.</summary>
    public string ConnectionString => _connectionString
        ?? throw new InvalidOperationException($"Backups need a database: ConnectionStrings:{options.ConnectionStringName} is not configured.");

    // ---- Settings -------------------------------------------------------------------------------------------------

    /// <summary>The settings, made with the defaults the first time they're read (the schedule then starts from that moment).</summary>
    public async Task<BackupSettings> SettingsAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        if (await ReadSettingsAsync(connection, cancellationToken) is { } settings)
        {
            return settings;
        }

        await using (NpgsqlCommand insert = new($"""
            INSERT INTO {_s}.backup_settings ("Id", "Enabled", "Times", "KeepDays", "Destination", "UpdatedAt")
            VALUES (1, true, @times, @keep, @destination, @now)
            ON CONFLICT ("Id") DO NOTHING
            """, connection))
        {
            insert.Parameters.AddWithValue("times", string.Join(',', BackupSchedule.DefaultTimes));
            insert.Parameters.AddWithValue("keep", BackupSchedule.DefaultKeepDays);
            insert.Parameters.AddWithValue("destination", BackupDestinations.Site);
            insert.Parameters.AddWithValue("now", DateTime.UtcNow);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        return await ReadSettingsAsync(connection, cancellationToken) ?? throw new InvalidOperationException("The backups' settings weren't made.");
    }

    public async Task SaveSettingsAsync(BackupSettings settings, CancellationToken cancellationToken)
    {
        await SettingsAsync(cancellationToken);
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand update = new($"""
            UPDATE {_s}.backup_settings SET "Enabled" = @enabled, "Times" = @times, "KeepDays" = @keep, "Destination" = @destination,
                "UpdatedAt" = @at, "UpdatedBy" = @by
            WHERE "Id" = 1
            """, connection);
        update.Parameters.AddWithValue("enabled", settings.Enabled);
        update.Parameters.AddWithValue("times", string.Join(',', settings.Times));
        update.Parameters.AddWithValue("keep", settings.KeepDays);
        update.Parameters.AddWithValue("destination", settings.Destination);
        update.Parameters.AddWithValue("at", settings.UpdatedAt);
        update.Parameters.Add(Uuid("by", settings.UpdatedBy));
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<BackupSettings?> ReadSettingsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand read = new($"""
            SELECT "Enabled", "Times", "KeepDays", "Destination", "UpdatedAt", "UpdatedBy" FROM {_s}.backup_settings WHERE "Id" = 1
            """, connection);
        await using NpgsqlDataReader row = await read.ExecuteReaderAsync(cancellationToken);
        return await row.ReadAsync(cancellationToken)
            ? new BackupSettings(row.GetBoolean(0), [.. row.GetString(1).Split(',', StringSplitOptions.RemoveEmptyEntries)], row.GetInt32(2), row.GetString(3),
                row.GetFieldValue<DateTime>(4), row.IsDBNull(5) ? null : row.GetGuid(5))
            : null;
    }

    // ---- Runs -----------------------------------------------------------------------------------------------------

    /// <summary>The latest runs, newest first.</summary>
    public async Task<List<BackupRun>> RecentRunsAsync(int count, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand read = new($"""SELECT {RunColumns} FROM {_s}.backup_runs ORDER BY "CreatedAt" DESC LIMIT @count""", connection);
        read.Parameters.AddWithValue("count", count);
        return await ReadRunsAsync(read, cancellationToken);
    }

    public async Task<BackupRun?> FindRunAsync(Guid id, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand read = new($"""SELECT {RunColumns} FROM {_s}.backup_runs WHERE "Id" = @id""", connection);
        read.Parameters.AddWithValue("id", id);
        return (await ReadRunsAsync(read, cancellationToken)).FirstOrDefault();
    }

    /// <summary>The run waiting or running, the oldest when there are several; null when there's none.</summary>
    public async Task<BackupRun?> WaitingRunAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand read = new($"""
            SELECT {RunColumns} FROM {_s}.backup_runs WHERE "State" IN ('queued', 'running') ORDER BY "CreatedAt" LIMIT 1
            """, connection);
        return (await ReadRunsAsync(read, cancellationToken)).FirstOrDefault();
    }

    /// <summary>A run asked for now, queued.</summary>
    public async Task AddRunAsync(BackupRun run, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand insert = new($"""
            INSERT INTO {_s}.backup_runs ("Id", "Trigger", "ScheduledFor", "RequestedBy", "State", "Destination", "CreatedAt", "Log")
            VALUES (@id, @trigger, @slot, @by, @state, @destination, @at, '')
            """, connection);
        insert.Parameters.AddWithValue("id", run.Id);
        insert.Parameters.AddWithValue("trigger", run.Trigger);
        insert.Parameters.Add(new NpgsqlParameter("slot", NpgsqlDbType.TimestampTz) { Value = (object?)run.ScheduledFor ?? DBNull.Value });
        insert.Parameters.Add(Uuid("by", run.RequestedBy));
        insert.Parameters.AddWithValue("state", run.State);
        insert.Parameters.AddWithValue("destination", run.Destination);
        insert.Parameters.AddWithValue("at", run.CreatedAt);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Queues the schedule's run for its slot, once across every server (the slot is unique); whether this call did.</summary>
    public async Task<bool> ClaimSlotAsync(DateTime slot, string destination, DateTime now, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand insert = new($"""
            INSERT INTO {_s}.backup_runs ("Id", "Trigger", "ScheduledFor", "State", "Destination", "CreatedAt", "Log")
            VALUES (@id, 'schedule', @slot, 'queued', @destination, @now, '')
            ON CONFLICT ("ScheduledFor") DO NOTHING
            """, connection);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("slot", slot);
        insert.Parameters.AddWithValue("destination", destination);
        insert.Parameters.AddWithValue("now", now);
        return await insert.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Fails the runs whose server stopped beating before <paramref name="stale"/>; how many.</summary>
    public async Task<int> FailStaleAsync(DateTime stale, DateTime now, string error, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand update = new($"""
            UPDATE {_s}.backup_runs SET "State" = 'failed', "FinishedAt" = @now, "Error" = @error
            WHERE "State" = 'running' AND ("Heartbeat" IS NULL OR "Heartbeat" < @stale)
            """, connection);
        update.Parameters.AddWithValue("now", now);
        update.Parameters.AddWithValue("error", error);
        update.Parameters.AddWithValue("stale", stale);
        return await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The oldest queued run, claimed for <paramref name="node"/>; null when there's none.</summary>
    public async Task<Guid?> ClaimNextAsync(string node, DateTime now, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand claim = new($"""
            UPDATE {_s}.backup_runs SET "State" = 'running', "Node" = @node, "Heartbeat" = @now
            WHERE "Id" = (SELECT "Id" FROM {_s}.backup_runs WHERE "State" = 'queued' ORDER BY "CreatedAt" LIMIT 1 FOR UPDATE SKIP LOCKED)
                AND "State" = 'queued'
            RETURNING "Id"
            """, connection);
        claim.Parameters.AddWithValue("node", node);
        claim.Parameters.AddWithValue("now", now);
        return await claim.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    /// <summary>A run started on <paramref name="node"/>, to <paramref name="folder"/>.</summary>
    public Task StartRunAsync(Guid id, DateTime started, string node, string folder, CancellationToken cancellationToken) =>
        ExecuteAsync($"""
            UPDATE {_s}.backup_runs SET "State" = 'running', "StartedAt" = @started, "Node" = @node, "Heartbeat" = @started, "Folder" = @folder
            WHERE "Id" = @id
            """, cancellationToken, ("id", id), ("started", started), ("node", node), ("folder", folder));

    /// <summary>The run's server says it still is.</summary>
    public Task BeatAsync(Guid id, DateTime now, CancellationToken cancellationToken) =>
        ExecuteAsync($"""UPDATE {_s}.backup_runs SET "Heartbeat" = @now WHERE "Id" = @id""", cancellationToken, ("id", id), ("now", now));

    public Task SetDatabaseBytesAsync(Guid id, long bytes, CancellationToken cancellationToken) =>
        ExecuteAsync($"""UPDATE {_s}.backup_runs SET "DatabaseBytes" = @bytes WHERE "Id" = @id""", cancellationToken, ("id", id), ("bytes", bytes));

    /// <summary>A run ended: done with its files counted, or failed with its error; its log either way.</summary>
    public async Task FinishRunAsync(Guid id, string state, DateTime finished, int? files, int? filesCopied, string? error, string log,
        CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand update = new($"""
            UPDATE {_s}.backup_runs SET "State" = @state, "FinishedAt" = @finished, "Files" = COALESCE(@files, "Files"),
                "FilesCopied" = COALESCE(@copied, "FilesCopied"), "Error" = @error, "Log" = @log
            WHERE "Id" = @id
            """, connection);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("state", state);
        update.Parameters.AddWithValue("finished", finished);
        update.Parameters.Add(new NpgsqlParameter("files", NpgsqlDbType.Integer) { Value = (object?)files ?? DBNull.Value });
        update.Parameters.Add(new NpgsqlParameter("copied", NpgsqlDbType.Integer) { Value = (object?)filesCopied ?? DBNull.Value });
        update.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        update.Parameters.AddWithValue("log", log);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The ended runs made before <paramref name="before"/> whose files are still where they went.</summary>
    public async Task<List<BackupRun>> ExpiredRunsAsync(DateTime before, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand read = new($"""
            SELECT {RunColumns} FROM {_s}.backup_runs
            WHERE "DeletedAt" IS NULL AND "Folder" IS NOT NULL AND "CreatedAt" < @before AND "State" IN ('done', 'failed')
            ORDER BY "CreatedAt"
            """, connection);
        read.Parameters.AddWithValue("before", before);
        return await ReadRunsAsync(read, cancellationToken);
    }

    public Task MarkDeletedAsync(Guid id, DateTime at, CancellationToken cancellationToken) =>
        ExecuteAsync($"""UPDATE {_s}.backup_runs SET "DeletedAt" = @at WHERE "Id" = @id""", cancellationToken, ("id", id), ("at", at));

    // ---- Download links -------------------------------------------------------------------------------------------

    public async Task AddDownloadAsync(Guid id, string tokenHash, Guid runId, string file, Guid by, DateTime created, DateTime expires,
        CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand insert = new($"""
            INSERT INTO {_s}.backup_downloads ("Id", "TokenHash", "RunId", "File", "RequestedBy", "CreatedAt", "ExpiresAt")
            VALUES (@id, @hash, @run, @file, @by, @created, @expires)
            """, connection);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("hash", tokenHash);
        insert.Parameters.AddWithValue("run", runId);
        insert.Parameters.AddWithValue("file", file);
        insert.Parameters.AddWithValue("by", by);
        insert.Parameters.AddWithValue("created", created);
        insert.Parameters.AddWithValue("expires", expires);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Uses a link up: once, before it expires, by the admin who asked for it. Its run and file; null when the link isn't
    /// one, is used, has expired, or is another's.
    /// </summary>
    public async Task<(Guid RunId, string File)?> TakeDownloadAsync(string tokenHash, Guid by, DateTime now, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand take = new($"""
            UPDATE {_s}.backup_downloads SET "UsedAt" = @now
            WHERE "TokenHash" = @hash AND "UsedAt" IS NULL AND "ExpiresAt" > @now AND "RequestedBy" = @by
            RETURNING "RunId", "File"
            """, connection);
        take.Parameters.AddWithValue("hash", tokenHash);
        take.Parameters.AddWithValue("by", by);
        take.Parameters.AddWithValue("now", now);
        await using NpgsqlDataReader row = await take.ExecuteReaderAsync(cancellationToken);
        return await row.ReadAsync(cancellationToken) ? (row.GetGuid(0), row.GetString(1)) : null;
    }

    // ---- Plumbing -------------------------------------------------------------------------------------------------

    /// <summary>A connection to the database, with the tables made the first time.</summary>
    public async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = new(ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (!_made)
            {
                await using NpgsqlCommand make = new(CreateTablesSql(_s), connection);
                await make.ExecuteNonQueryAsync(cancellationToken);
                _made = true;
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await OpenAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static NpgsqlParameter Uuid(string name, Guid? value) => new(name, NpgsqlDbType.Uuid) { Value = (object?)value ?? DBNull.Value };

    private static async Task<List<BackupRun>> ReadRunsAsync(NpgsqlCommand read, CancellationToken cancellationToken)
    {
        List<BackupRun> runs = [];
        await using NpgsqlDataReader r = await read.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            runs.Add(new BackupRun(
                r.GetGuid(0), r.GetString(1), Time(r, 2), r.IsDBNull(3) ? null : r.GetGuid(3), r.GetString(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6), r.GetFieldValue<DateTime>(7), Time(r, 8), Time(r, 9), r.IsDBNull(10) ? null : r.GetString(10),
                Time(r, 11), r.IsDBNull(12) ? null : r.GetInt64(12), r.IsDBNull(13) ? null : r.GetInt32(13), r.IsDBNull(14) ? null : r.GetInt32(14),
                r.IsDBNull(15) ? null : r.GetString(15), r.GetString(16), Time(r, 17)));
        }

        return runs;
    }

    private static DateTime? Time(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTime>(i);
}
