using System.IO.Pipes;

internal sealed class QuickVisibility : BackgroundService
{
    private const string Command = "opendrop-quick:toggle";
    private readonly string pipeName;
    private readonly NearbyDevices nearby;
    private readonly ConnectionRequests connections;
    private readonly string preferencePath;
    private readonly object preferenceLock = new();
    private readonly TaskCompletionSource<Func<bool>> showWindow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile string mode;
    private readonly string tilePath;
    private readonly TaskCompletionSource<Func<string, bool>> sendFile = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool TileEnabled => !File.Exists(tilePath);

    public void SetTileEnabled(bool enabled)
    {
        if (enabled) File.Delete(tilePath);
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tilePath)!);
            File.WriteAllText(tilePath, "");
        }
    }

    public void RegisterFileSender(Func<string, bool> send) => sendFile.TrySetResult(send);

    public static Task<bool> TryQueueFileAsync(int port, string path, int timeoutMilliseconds)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(path);
        if (bytes.Length is 0 or > 131072) return Task.FromResult(false);
        var message = new byte[5 + bytes.Length];
        message[0] = 7;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1), bytes.Length);
        bytes.CopyTo(message, 5);
        return SendAsync(port, 7, timeoutMilliseconds, message);
    }

    public QuickVisibility(NearbyDevices nearby, ConnectionRequests connections, string directory, int port)
    {
        this.nearby = nearby;
        this.connections = connections;
        pipeName = GetPipeName(port);
        tilePath = Path.Combine(port == 5180 && OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenDropWindows")
            : directory, "quick-tile-hidden");
        preferencePath = Path.Combine(directory, "quick-visibility.txt");
        try { mode = File.ReadAllText(preferencePath) == "lan" ? "lan" : "friends"; }
        catch (IOException) { mode = "friends"; }
        catch (UnauthorizedAccessException) { mode = "friends"; }
    }

    public string Mode => mode;

    private static string GetPipeName(int port)
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var name = $"OpenDrop.QuickVisibility.{process.SessionId}";
        return port == 5180 ? name : $"{name}.{port}";
    }

    public bool SetMode(string value)
    {
        if (value is not ("friends" or "lan")) return false;
        lock (preferenceLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(preferencePath)!);
            var temporary = preferencePath + ".tmp";
            File.WriteAllText(temporary, value);
            File.Move(temporary, preferencePath, overwrite: true);
            mode = value;
        }
        return true;
    }

    public static async Task SendAsync(string command)
    {
        if (!string.Equals(command, Command, StringComparison.OrdinalIgnoreCase)) return;
        await TrySendAsync(5180);
    }

    public static Task<bool> TrySendAsync(int port, byte command = 1) => SendAsync(port, command, 850);

    public static Task<bool> TryShowAsync(int port, int timeoutMilliseconds) =>
        SendAsync(port, 2, timeoutMilliseconds);

    public void RegisterWindow(Func<bool> show) => showWindow.TrySetResult(show);

    private static async Task<bool> SendAsync(int port, byte command, int timeoutMilliseconds, byte[]? payload = null)
    {
        var expectsReply = command is 2 or 5 or 6 or 7;
        using var pipe = new NamedPipeClientStream(".", GetPipeName(port),
            expectsReply ? PipeDirection.InOut : PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMilliseconds));
        try
        {
            await pipe.ConnectAsync(timeout.Token);
            var message = new byte[] { command };
            await pipe.WriteAsync(payload ?? message, timeout.Token);
            return !expectsReply || (await pipe.ReadAsync(message, timeout.Token) == 1 &&
                message[0] == (command == 2 ? 3 : command == 5 ? 17 : command == 6 ? 18 : 8));
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    public void Toggle()
    {
        nearby.ToggleQuickVisibility(Mode == "friends");
        connections.ClearPending();
    }

    public void Apply(byte command)
    {
        if (command == 1)
        {
            Toggle();
            return;
        }
        if (command is not (5 or 6)) return;
        var friendsOnly = command == 6;
        SetMode(friendsOnly ? "friends" : "lan");
        nearby.SetQuickVisibility(friendsOnly);
        connections.ClearPending();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                var command = new byte[1];
                if (await pipe.ReadAsync(command, timeout.Token) != 1) continue;
                if (command[0] == 1) Toggle();
                else if (command[0] is 5 or 6)
                {
                    Apply(command[0]);
                    await pipe.WriteAsync(new byte[] { (byte)(16 + nearby.QuickVisibilityState) }, timeout.Token);
                }
                else if (command[0] == 4)
                    await pipe.WriteAsync(new byte[] { (byte)(16 + nearby.QuickVisibilityState) }, timeout.Token);
                else if (command[0] == 7)
                {
                    var size = new byte[4];
                    await pipe.ReadExactlyAsync(size, timeout.Token);
                    var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(size);
                    if (length is <= 0 or > 131072) continue;
                    var bytes = new byte[length];
                    await pipe.ReadExactlyAsync(bytes, timeout.Token);
                    var path = System.Text.Encoding.UTF8.GetString(bytes);
                    if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) continue;
                    var queue = await sendFile.Task.WaitAsync(timeout.Token);
                    if (queue(path)) await pipe.WriteAsync(new byte[] { 8 }, timeout.Token);
                }
                else if (command[0] == 2)
                {
                    var show = await showWindow.Task.WaitAsync(timeout.Token);
                    if (show()) await pipe.WriteAsync(new byte[] { 3 }, timeout.Token);
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            catch (IOException) { await Task.Delay(250, stoppingToken); }
            catch (UnauthorizedAccessException) { await Task.Delay(250, stoppingToken); }
        }
    }
}
