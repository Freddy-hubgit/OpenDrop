using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class Inbox
{
    private const int HistoryLimit = 20;
    private readonly object gate = new();
    private readonly string folder;
    private readonly string historyPath;
    private readonly string mutexName;
    private Receipt[] receipts = [];
    private volatile bool historySaveFailed;

    public Inbox(string folder, string dataDirectory)
    {
        this.folder = folder;
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (OperatingSystem.IsWindows()) normalized = normalized.ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        historyPath = Path.Combine(dataDirectory, $"transfers-{key}.json");
        var statePath = Path.GetFullPath(historyPath);
        if (OperatingSystem.IsWindows()) statePath = statePath.ToUpperInvariant();
        mutexName = "OpenDrop-History-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(statePath)));
        try { receipts = ReadHistory(); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            historySaveFailed = true;
        }
    }

    public Receipt[] RecentReceipts()
    {
        lock (gate) return receipts.ToArray();
    }

    public bool HistorySaveFailed => historySaveFailed;

    public void RecordQuickShare(string name, long bytes, string? sender)
    {
        if (!IsValidName(name) || !File.Exists(Path.Combine(folder, name))) return;
        AddReceipt(new(Guid.NewGuid().ToString("N"), name, name, bytes, DateTimeOffset.UtcNow, sender));
    }

    public void RecordOutgoing(string name, long bytes, string? recipient = null)
    {
        if (!IsValidNameForStorage(name) || name.Length > 255 || name.Any(char.IsControl) || bytes < 0) return;
        AddReceipt(new(Guid.NewGuid().ToString("N"), name, null, bytes, DateTimeOffset.UtcNow,
            IsOutgoing: true, Recipient: recipient));
    }

    public string? GetReceiptPath(string id)
    {
        Receipt? receipt;
        lock (gate) receipt = receipts.FirstOrDefault(item => item.Id == id);
        return receipt is { IsOutgoing: false, StoredName: { } name } && IsValidNameForStorage(name)
            ? Path.Combine(folder, name) : null;
    }

    private static bool IsValidNameForStorage(string? name) =>
        name is { Length: > 0 } && name is not "." and not ".." &&
        Path.GetFileName(name) == name && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private Receipt[] ReadHistory()
    {
        try
        {
            using var stream = File.Open(historyPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return (JsonSerializer.Deserialize<Receipt[]>(stream) ?? [])
                .Where(receipt => receipt is not null && Guid.TryParseExact(receipt.Id, "N", out _) &&
                    (receipt.IsOutgoing ? IsValidNameForStorage(receipt.Name) : IsValidNameForStorage(receipt.StoredName)))
                .TakeLast(HistoryLimit).ToArray();
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    private void AddReceipt(Receipt receipt)
    {
        lock (gate)
        {
            receipts = [.. receipts.TakeLast(HistoryLimit - 1), receipt];
            var temporary = historyPath + $".{Guid.NewGuid():N}.part";
            try
            {
                using var mutex = new Mutex(false, mutexName);
                bool acquired;
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(1)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    historySaveFailed = true;
                    return;
                }
                try
                {
                    var merged = ReadHistory().Concat(receipts)
                        .DistinctBy(item => item.Id)
                        .OrderBy(item => item.ReceivedAt).TakeLast(HistoryLimit).ToArray();
                    Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                    {
                        JsonSerializer.Serialize(stream, merged);
                        stream.Flush(flushToDisk: true);
                    }
                    File.Move(temporary, historyPath, overwrite: true);
                    receipts = merged;
                    historySaveFailed = false;
                }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                historySaveFailed = true;
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // The original name is metadata only. Disk names always begin with a server-generated ID.
    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= 120 } && !string.IsNullOrWhiteSpace(name) &&
        name is not "." and not ".." && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.Any(character => char.IsControl(character) || "<>:\"/\\|?*".Contains(character));

    public async Task<Receipt> SaveAsync(string name, Stream input, long limit, CancellationToken cancellation, string? sender = null)
    {
        Directory.CreateDirectory(folder);
        var id = Guid.NewGuid().ToString("N");
        var storedName = $"{id}_{name}";
        var temporaryPath = Path.Combine(folder, $".{id}.part");
        var finalPath = Path.Combine(folder, storedName);
        long total = 0;

        try
        {
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellation)) != 0)
                {
                    total += read;
                    if (total > limit)
                        throw new UploadTooLargeException();
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
                }
                await output.FlushAsync(cancellation);
            }

            cancellation.ThrowIfCancellationRequested();
            File.Move(temporaryPath, finalPath);
            var receipt = new Receipt(id, name, storedName, total, DateTimeOffset.UtcNow, sender);
            AddReceipt(receipt);
            return receipt;
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}

internal sealed record Receipt(string Id, string Name, string? StoredName, long Bytes, DateTimeOffset ReceivedAt,
    string? Sender = null, bool IsOutgoing = false, string? Recipient = null);
internal sealed class UploadTooLargeException : Exception { }
