using System.IO.Pipes;

internal sealed class QuickVisibility : BackgroundService
{
    private const string Command = "opendrop-quick:toggle";
    private readonly string pipeName;
    private readonly NearbyDevices nearby;
    private readonly ConnectionRequests connections;
    private readonly string preferencePath;
    private readonly object preferenceLock = new();
    private volatile string mode;

    public QuickVisibility(NearbyDevices nearby, ConnectionRequests connections, string directory, int port)
    {
        this.nearby = nearby;
        this.connections = connections;
        pipeName = GetPipeName(port);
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

    public static async Task<bool> TrySendAsync(int port)
    {
        using var pipe = new NamedPipeClientStream(".", GetPipeName(port), PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(850));
        try
        {
            await pipe.ConnectAsync(timeout.Token);
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        return false;
    }

    public void Toggle()
    {
        nearby.ToggleQuickVisibility(Mode == "friends");
        connections.ClearPending();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                var command = new byte[1];
                if (await pipe.ReadAsync(command, timeout.Token) != 1 || command[0] != 1) continue;
                Toggle();
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            catch (IOException) { await Task.Delay(250, stoppingToken); }
        }
    }
}
