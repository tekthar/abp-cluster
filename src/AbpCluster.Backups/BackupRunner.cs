using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AbpCluster.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Volo.Abp.BlobStoring;
using Volo.Abp.DependencyInjection;

namespace AbpCluster.Backups;

/// <summary>
/// Makes one backup, on the server that claimed it: <c>pg_dump</c> into a file under the data root, saved to the place as
/// <c>backups/{prefix}{time}/database.dump</c>, with <c>files.json</c> (every stored file) and a <c>README.txt</c>; to
/// a place other than the site's storage, the stored files too, each copied once to <c>backups/files/{store}/{name}</c>.
/// Then the backups older than the days kept are deleted from where they went.
/// </summary>
public sealed class BackupRunner(IRootServiceProvider root, BackupStore store, BackupDestinations destinations, IBackupPlaces places,
    BackupsOptions options, IConfiguration configuration, ILogger<BackupRunner> logger)
{
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(30);

    /// <summary>A run whose server hasn't beaten for this long is taken to have died with it.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromMinutes(3);

    private const int LogLimit = 8000;

    // A run outlives any request, so its scopes come from the root.
    private IServiceScopeFactory Scopes => root.GetRequiredService<IServiceScopeFactory>();

    public async Task RunAsync(Guid runId, string node, CancellationToken cancellationToken)
    {
        StringBuilder log = new();
        DateTime started = DateTime.UtcNow;
        string folder = options.FolderPrefix + started.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        await store.StartRunAsync(runId, started, node, $"backups/{folder}", cancellationToken);

        using CancellationTokenSource beating = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task heart = BeatAsync(runId, beating.Token);
        string dump = Path.Combine(destinations.WorkFolder, $"{runId:N}.dump");
        try
        {
            BackupRun run = await store.FindRunAsync(runId, cancellationToken) ?? throw new BackupFailedException("The run is gone.");
            BackupDestination destination = destinations.Find(run.Destination)
                ?? throw new BackupFailedException($"\"{run.Destination}\" isn't a destination the server names any more: choose another in {options.SettingsPlace}.");
            if (places.Problem(destination.Key) is { } problem)
            {
                throw new BackupFailedException(problem);
            }

            Say(log, $"To {destination.Label} ({destination.Settings.Describe()}), {run.Folder}");

            await using AsyncServiceScope scope = Scopes.CreateAsyncScope();
            IBlobContainerFactory containers = scope.ServiceProvider.GetRequiredService<IBlobContainerFactory>();
            IBlobContainer target = containers.Create(destination.Container);

            // Encrypted when the server has the key: the dump and the copies of files, which only it opens. The dump is
            // encrypted as pg_dump writes it, so the database is never on this server's disk in the clear.
            byte[]? key = BackupCrypto.KeyFrom(configuration[options.Setting("EncryptionKey")], options.Setting("EncryptionKey"));
            string written = key is null ? dump : dump + BackupCrypto.Suffix;
            long bytes = await DumpAsync(written, key, log, cancellationToken);
            await using (FileStream read = File.OpenRead(written))
            {
                await target.SaveAsync($"{folder}/database.dump{(key is null ? "" : BackupCrypto.Suffix)}", read, overrideExisting: true, cancellationToken);
            }

            Say(log, $"Database saved: {bytes:N0} bytes{(key is null ? "" : ", encrypted")}");
            await store.SetDatabaseBytesAsync(runId, bytes, cancellationToken);

            (int files, int copied, int missing) = await FilesAsync(scope.ServiceProvider, containers, target, destination, folder, log, key, cancellationToken);
            await SaveTextAsync(target, $"{folder}/README.txt", Readme(folder, destination, bytes, files, copied, key is not null), cancellationToken);
            await store.FinishRunAsync(runId, BackupRunStates.Done, DateTime.UtcNow, files, copied, null, Tail(log.ToString()), cancellationToken);
            if (missing > 0)
            {
                logger.LogWarning("Backup {Folder}: {Missing} stored files weren't found to copy", folder, missing);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            string error = ex is BackupFailedException ? ex.Message : "The backup failed: " + ex.Message;
            logger.LogError(ex, "Backup {RunId} failed", runId);
            Say(log, error);
            await store.FinishRunAsync(runId, BackupRunStates.Failed, DateTime.UtcNow, null, null, error, Tail(log.ToString()), CancellationToken.None);
        }
        finally
        {
            await beating.CancelAsync();
            await heart.ContinueWith(_ => { }, TaskScheduler.Default);
            File.Delete(dump);
            File.Delete(dump + BackupCrypto.Suffix);
        }

        await PruneAsync(cancellationToken);
    }

    /// <summary>
    /// Runs <c>pg_dump</c> into the file, encrypted as it comes when there's a key; its error output goes to the log, and a
    /// dump that isn't one fails the run. Returns the dump's own size.
    /// </summary>
    private async Task<long> DumpAsync(string path, byte[]? key, StringBuilder log, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinations.WorkFolder);
        ProcessStartInfo start = PgDump.StartInfo(configuration, store.ConnectionString, options.Section);
        Say(log, $"Dumping the database with {start.FileName}");
        using Process process = Process.Start(start) ?? throw new BackupFailedException($"{start.FileName} didn't start.");
        // A dump that hangs is stopped after its time (BackupsOptions.DumpTimeout), and with the server.
        // Stopping it ends its output too, since a read from a pipe may not heed the token by itself.
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using CancellationTokenRegistration stop = limit.Token.Register(() => Stop(process));
        limit.CancelAfter(options.DumpTimeout);
        bool TimedOut() => limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
        Task<string> errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        Watched dumped = new(process.StandardOutput.BaseStream);
        try
        {
            await using (FileStream write = File.Create(path))
            {
                if (key is null)
                {
                    await dumped.CopyToAsync(write, limit.Token);
                }
                else
                {
                    await BackupCrypto.EncryptAsync(dumped, write, key, options.Encryption, limit.Token);
                }
            }

            await process.WaitForExitAsync(limit.Token);
        }
        catch (Exception ex) when (TimedOut() && ex is OperationCanceledException or IOException)
        {
            // Its output ended as it was stopped; what was read isn't a dump.
        }
        finally
        {
            Stop(process);
        }

        if (TimedOut())
        {
            throw new BackupFailedException($"pg_dump didn't finish within {Duration(options.DumpTimeout)}, so it was stopped.");
        }

        string said = (await errors).Trim();
        if (said.Length > 0)
        {
            Say(log, said.Length > 2000 ? said[..2000] + "…" : said);
        }

        if (process.ExitCode != 0)
        {
            throw new BackupFailedException($"pg_dump stopped with exit code {process.ExitCode}: {said.Split('\n').LastOrDefault()?.Trim()}");
        }

        // A dump in the custom format starts with "PGDMP": anything else (an empty file, a wrapper's message) isn't one.
        if (Encoding.ASCII.GetString(dumped.Head) != "PGDMP")
        {
            throw new BackupFailedException("pg_dump's output isn't a dump in the custom format.");
        }

        return dumped.Count;
    }

    /// <summary>pg_dump's output as it's read: how much there was, and its first five bytes.</summary>
    private sealed class Watched(Stream inner) : Stream
    {
        private readonly byte[] _head = new byte[5];

        public long Count { get; private set; }

        public ReadOnlySpan<byte> Head => _head.AsSpan(0, (int)Math.Min(Count, _head.Length));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken);
            Seen(buffer.Span[..read]);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            Seen(buffer.AsSpan(offset, read));
            return read;
        }

        private void Seen(ReadOnlySpan<byte> bytes)
        {
            if (Count < _head.Length)
            {
                bytes[..(int)Math.Min(bytes.Length, _head.Length - Count)].CopyTo(_head.AsSpan((int)Count));
            }

            Count += bytes.Length;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => Count; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Lists every stored file in <c>files.json</c>; to another place, copies those it doesn't have yet.</summary>
    private async Task<(int Files, int Copied, int Missing)> FilesAsync(IServiceProvider services, IBlobContainerFactory containers, IBlobContainer target,
        BackupDestination destination, string folder, StringBuilder log, byte[]? key, CancellationToken cancellationToken)
    {
        List<StoredFile> listed = [];
        int copied = 0, missing = 0;
        foreach (IStoredFiles source in services.GetServices<IStoredFiles>())
        {
            await foreach (StoredFile file in source.ListAsync(cancellationToken))
            {
                listed.Add(file);
                if (destination.IsSite)
                {
                    continue;
                }

                // A file that can be saved again under its name is kept by version: its hash in the copy's name.
                string name = file is { Replaceable: true, Sha256: { Length: >= 16 } sha } ? $"files/{file.Store}/{file.Name}.{sha[..16]}" : $"files/{file.Store}/{file.Name}";
                name += key is null ? "" : BackupCrypto.Suffix; // an encrypted copy beside any plain one from before the key
                if (await target.ExistsAsync(name, cancellationToken))
                {
                    continue;
                }

                await using Stream? stream = await containers.Create(file.Store).GetOrNullAsync(file.Name, cancellationToken);
                if (stream is null)
                {
                    missing++;
                    continue;
                }

                if (key is null)
                {
                    await target.SaveAsync(name, stream, overrideExisting: true, cancellationToken);
                }
                else
                {
                    string sealed_ = Path.Combine(destinations.WorkFolder, $"{Guid.NewGuid():N}{BackupCrypto.Suffix}");
                    try
                    {
                        await using (FileStream write = File.Create(sealed_))
                        {
                            await BackupCrypto.EncryptAsync(stream, write, key, options.Encryption, cancellationToken);
                        }

                        await using FileStream read = File.OpenRead(sealed_);
                        await target.SaveAsync(name, read, overrideExisting: true, cancellationToken);
                    }
                    finally
                    {
                        File.Delete(sealed_);
                    }
                }

                copied++;
            }
        }

        await SaveTextAsync(target, $"{folder}/files.json",
            JsonSerializer.Serialize(listed.Select(f => new { store = f.Store, name = f.Name, sha256 = f.Sha256 }), new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken);
        Say(log, destination.IsSite
            ? $"{listed.Count:N0} stored files listed; they're in this storage already"
            : $"{listed.Count:N0} stored files listed, {copied:N0} copied (the rest were there from earlier backups){(missing > 0 ? $", {missing:N0} not found" : "")}");
        return (listed.Count, copied, missing);
    }

    private string Readme(string folder, BackupDestination destination, long bytes, int files, int copied, bool encrypted) =>
        string.Join('\n',
            $"{options.ReadmeTitle} {folder[options.FolderPrefix.Length..]}",
            encrypted
                ? $"database: database.dump.enc (pg_dump custom, {bytes} bytes before encryption)"
                : $"database: database.dump (pg_dump custom, {bytes} bytes)",
            encrypted
                ? $"encrypted: AES-256-GCM with the server's {options.Setting("EncryptionKey")} (the database and the copies of files, *.enc); {options.DecryptHint}"
                : $"encrypted: no (set {options.Setting("EncryptionKey")} to encrypt the next ones)",
            $"files: files.json lists {files} stored files" + (destination.IsSite
                ? ", which are in this storage already"
                : $"; they're under backups/files/{{store}}/{{name}} here ({copied} copied by this run)"),
            $"restore: {options.RestoreHint}") + "\n";

    /// <summary>Deletes the backups older than the days kept, from wherever each went; a place gone leaves its row.</summary>
    public async Task PruneAsync(CancellationToken cancellationToken)
    {
        BackupSettings settings = await store.SettingsAsync(cancellationToken);
        DateTime before = DateTime.UtcNow.AddDays(-settings.KeepDays);
        List<BackupRun> old = await store.ExpiredRunsAsync(before, cancellationToken);
        if (old.Count == 0)
        {
            return;
        }

        await using AsyncServiceScope scope = Scopes.CreateAsyncScope();
        IBlobContainerFactory containers = scope.ServiceProvider.GetRequiredService<IBlobContainerFactory>();
        foreach (BackupRun run in old)
        {
            if (destinations.Find(run.Destination) is not { } destination)
            {
                continue;
            }

            IBlobContainer target = containers.Create(destination.Container);
            string folder = run.Folder!["backups/".Length..];
            foreach (string name in BackupService.Files) // an encrypted backup's dump too (database.dump.enc)
            {
                await target.DeleteAsync($"{folder}/{name}", cancellationToken);
            }

            await store.MarkDeletedAsync(run.Id, DateTime.UtcNow, cancellationToken);
        }
    }

    private async Task BeatAsync(Guid runId, CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(Beat);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await store.BeatAsync(runId, DateTime.UtcNow, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static Task SaveTextAsync(IBlobContainer target, string name, string text, CancellationToken cancellationToken) =>
        target.SaveAsync(name, Encoding.UTF8.GetBytes(text), overrideExisting: true, cancellationToken);

    /// <summary>Stops pg_dump (and a wrapper's children) unless it has stopped already.</summary>
    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // it stopped meanwhile
        }
    }

    private static string Duration(TimeSpan time) =>
        time.TotalHours >= 1 ? $"{time.TotalHours:0.#} hours" : time.TotalMinutes >= 1 ? $"{time.TotalMinutes:0.#} minutes" : $"{time.TotalSeconds:0.#} seconds";

    private static void Say(StringBuilder log, string line) =>
        log.Append(DateTime.UtcNow.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append(' ').AppendLine(line);

    private static string Tail(string log) => log.Length > LogLimit ? "…" + log[^LogLimit..] : log;
}
