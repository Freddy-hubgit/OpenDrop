using System.IO.Pipes;

internal sealed class QuickVisibility : BackgroundService
{
    private const string Command = "opendrop-quick:toggle";
    private static string PipeName { get; } = GetPipeName();
    private readonly NearbyDevices nearby;
    private readonly ConnectionRequests connections;
    private readonly string preferencePath;
    private readonly object preferenceLock = new();
    private volatile string mode;

    public QuickVisibility(NearbyDevices nearby, ConnectionRequests connections, string directory)
    {
        this.nearby = nearby;
        this.connections = connections;
        preferencePath = Path.Combine(directory, "quick-visibility.txt");
        try { mode = File.ReadAllText(preferencePath) == "lan" ? "lan" : "friends"; }
        catch (IOException) { mode = "friends"; }
        catch (UnauthorizedAccessException) { mode = "friends"; }
    }

    public string Mode => mode;

    private static string GetPipeName()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return $"OpenDrop.QuickVisibility.{process.SessionId}";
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
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(850));
        try
        {
            await pipe.ConnectAsync(timeout.Token);
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                var command = new byte[1];
                if (await pipe.ReadAsync(command, timeout.Token) != 1 || command[0] != 1) continue;
                nearby.ToggleQuickVisibility(Mode == "friends");
                connections.ClearPending();
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            catch (IOException) { await Task.Delay(250, stoppingToken); }
        }
    }
}
