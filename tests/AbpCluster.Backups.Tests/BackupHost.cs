using System.Runtime.CompilerServices;
using AbpCluster.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Volo.Abp;
using Volo.Abp.Modularity;

namespace AbpCluster.Backups.Tests;

/// <summary>
/// The tests' PostgreSQL: one on localhost:5432 (postgres/postgres), or the server ABP_CLUSTER_TEST_POSTGRES names. Each
/// test keeps its tables in a schema of its own, dropped after it.
/// </summary>
internal static class Db
{
    public static string Server =>
        Environment.GetEnvironmentVariable("ABP_CLUSTER_TEST_POSTGRES") is { Length: > 0 } server ? server : "Host=localhost;Port=5432;Username=postgres;Password=postgres";

    public static string NewSchema() => "backups_" + Guid.NewGuid().ToString("N")[..12];

    public static async Task DropAsync(string schema)
    {
        await using NpgsqlConnection connection = new(Server);
        await connection.OpenAsync();
        await using NpgsqlCommand drop = new($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
        await drop.ExecuteNonQueryAsync();
    }

    public static async Task ExecuteAsync(string sql)
    {
        await using NpgsqlConnection connection = new(Server);
        await connection.OpenAsync();
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>An app with backups and nothing else: its schema, a store of its own, its words, and no worker running by itself.</summary>
[DependsOn(typeof(AbpClusterBackupsModule))]
public sealed class BackupHost : AbpModule
{
    public override void PreConfigureServices(ServiceConfigurationContext context)
    {
        IConfiguration configuration = context.Services.GetConfiguration();
        PreConfigure<ClusterStorageOptions>(o => o.Stores.Add("things"));
        PreConfigure<BackupsOptions>(o =>
        {
            o.Schema = configuration["Test:Schema"] ?? "cluster";
            o.DataRoot = configuration["Test:DataRoot"];
            o.FolderPrefix = "app-";
            o.ReadmeTitle = "App backup";
            o.SettingsPlace = "Settings › Backups";
            o.DecryptHint = "decrypt with the app's own tool";
            o.Encryption = new BackupCryptoFormat("APPENC02", "APPENC01");
            o.RunWorker = false;
            if (configuration["Test:DumpTimeout"] is { Length: > 0 } timeout)
            {
                o.DumpTimeout = TimeSpan.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture);
            }
        });
    }

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.AddTransient<IStoredFiles, ListedFiles>();
        context.Services.AddSingleton<Places>();
        context.Services.AddSingleton<IBackupPlaces>(sp => sp.GetRequiredService<Places>());
    }

    /// <summary>Starts the app with the database, a schema, a data root, and any more settings.</summary>
    public static async Task<IAbpApplicationWithInternalServiceProvider> StartAsync(string schema, string root, params (string Key, string Value)[] settings)
    {
        Dictionary<string, string?> all = new()
        {
            ["ConnectionStrings:Default"] = Db.Server,
            ["Test:Schema"] = schema,
            ["Test:DataRoot"] = root,
            ["Storage:FileSystem:Path"] = Path.Combine(root, "site"),
            ["Backup:PgDump"] = FakeDump.Command,
            ["Backup:PgDumpArguments:0"] = FakeDump.Flag,
            ["Backup:PgDumpArguments:1"] = FakeDump.Writes("PGDMP-a-dump"),
        };
        foreach ((string key, string value) in settings)
        {
            all[key] = value;
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(all).Build();
        IAbpApplicationWithInternalServiceProvider app = await AbpApplicationFactory.CreateAsync<BackupHost>(o => o.Services.ReplaceConfiguration(configuration));
        await app.InitializeAsync();
        return app;
    }
}

/// <summary>A pg_dump stand-in, through the shell: what it writes, or how it fails.</summary>
internal static class FakeDump
{
    public static string Command => OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";

    public static string Flag => OperatingSystem.IsWindows() ? "/c" : "-c";

    /// <summary>Writes <paramref name="text"/> and succeeds. pg_dump's own arguments come after, and the shell ignores them (cmd echoes them on).</summary>
    public static string Writes(string text) => OperatingSystem.IsWindows() ? $"echo {text}" : $"printf {text}";

    /// <summary>Waits <paramref name="seconds"/> saying nothing, as a pg_dump that can't connect would. (<c>rem</c> takes pg_dump's arguments on Windows.)</summary>
    public static string Sleeps(int seconds) => OperatingSystem.IsWindows() ? $"ping -n {seconds + 1} 127.0.0.1 >NUL & rem" : $"sleep {seconds}";

    /// <summary>Says <paramref name="words"/> on its error output and stops with code 3.</summary>
    public static string Fails(string words) => OperatingSystem.IsWindows() ? $"echo {words} 1>&2 & exit 3" : $"echo {words} >&2; exit 3";
}

/// <summary>The files the "app" names, as its tables would: set by each test.</summary>
public sealed class ListedFiles : IStoredFiles
{
    public static List<StoredFile> Files { get; } = [];

    public async IAsyncEnumerable<StoredFile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (StoredFile file in Files.ToList())
        {
            await Task.Yield();
            yield return file;
        }
    }
}

/// <summary>The places' problems as the "app" knows them: set by each test.</summary>
public sealed class Places : IBackupPlaces
{
    public Dictionary<string, string> Problems { get; } = [];

    public string? Problem(string key) => Problems.GetValueOrDefault(key);
}
