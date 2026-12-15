using System.Text.Json;

namespace Lantern.Core.Usage;

/// <summary>
/// Saves usage history next to settings.json as usage.json, with a backup copy so a
/// crash or power cut in the middle of a save cannot wipe the history.
/// </summary>
public sealed class UsageStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly string directory;
    private readonly string usagePath;
    private readonly string backupPath;
    private readonly SemaphoreSlim saveLock = new(1, 1);
    private long lastSavedVersion = -1;

    public UsageStore(string? directory = null)
    {
        this.directory = directory ??
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LANternControl");
        usagePath = Path.Combine(this.directory, "usage.json");
        backupPath = Path.Combine(this.directory, "usage.backup.json");
    }

    public async Task LoadAsync(
        UsageTracker tracker,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        var snapshot = await TryLoadAsync(usagePath, cancellationToken) ??
                       await TryLoadAsync(backupPath, cancellationToken);
        if (snapshot is not null)
        {
            tracker.Import(snapshot);
        }

        lastSavedVersion = tracker.Version;
    }

    /// <summary>Writes the history only when something changed. Returns true if it wrote.</summary>
    public async Task<bool> SaveIfChangedAsync(
        UsageTracker tracker,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        if (tracker.Version == Interlocked.Read(ref lastSavedVersion))
        {
            return false;
        }

        await SaveAsync(tracker, cancellationToken);
        return true;
    }

    public async Task SaveAsync(
        UsageTracker tracker,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        await saveLock.WaitAsync(cancellationToken);
        try
        {
            var versionAtExport = tracker.Version;
            var snapshot = tracker.ExportSnapshot();
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, $"usage-{Guid.NewGuid():N}.tmp");
            var backupTemporaryPath = Path.Combine(directory, $"usage-backup-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var stream = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    await JsonSerializer.SerializeAsync(
                        stream,
                        snapshot,
                        JsonOptions,
                        cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }

                File.Copy(temporaryPath, backupTemporaryPath);
                File.Move(backupTemporaryPath, backupPath, overwrite: true);
                File.Move(temporaryPath, usagePath, overwrite: true);
                Interlocked.Exchange(ref lastSavedVersion, versionAtExport);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }

                if (File.Exists(backupTemporaryPath))
                {
                    File.Delete(backupTemporaryPath);
                }
            }
        }
        finally
        {
            saveLock.Release();
        }
    }

    private static async Task<UsageSnapshot?> TryLoadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);
            return await JsonSerializer.DeserializeAsync<UsageSnapshot>(
                stream,
                JsonOptions,
                cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
