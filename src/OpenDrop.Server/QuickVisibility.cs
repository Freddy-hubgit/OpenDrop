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

    public static Task<bool> TrySendAsync(int port) => SendAsync(port, show: false, 850);

    public static Task<bool> TryShowAsync(int port, int timeoutMilliseconds) =>
        SendAsync(port, show: true, timeoutMilliseconds);

    public void RegisterWindow(Func<bool> show) => showWindow.TrySetResult(show);

    private static async Task<bool> SendAsync(int port, bool show, int timeoutMilliseconds)
    {
        using var pipe = new NamedPipeClientStream(".", GetPipeName(port),
            show ? PipeDirection.InOut : PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMilliseconds));
        try
        {
            await pipe.ConnectAsync(timeout.Token);
            var message = new byte[] { show ? (byte)2 : (byte)1 };
            await pipe.WriteAsync(message, timeout.Token);
            return !show || (await pipe.ReadAsync(message, timeout.Token) == 1 && message[0] == 3);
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
                else if (command[0] == 4)
                    await pipe.WriteAsync(new byte[] { (byte)(16 + nearby.QuickVisibilityState) }, timeout.Token);
                else if (command[0] == 2)
                {
                    var show = await showWindow.Task.WaitAsync(timeout.Token);
                    if (show()) await pipe.WriteAsync(new byte[] { 3 }, timeout.Token);
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            catch (IOException) { await Task.Delay(250, stoppingToken); }
        }
    }
}
