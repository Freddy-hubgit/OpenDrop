using Microsoft.Web.WebView2.WinForms;
using System.Windows.Forms;

internal sealed class DesktopWindow : Form
{
    private readonly CancellationTokenSource closed = new();
    private string? restartExecutable;

    public DesktopWindow(string url, string? startupError, string? transferUrl, Inbox? inbox, QuickShareReceiver? quickShare, string? taskbarShortcut)
    {
        Text = "OpenDrop Windows";
        var appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        if (appIcon is not null)
        {
            Icon = appIcon;
            Disposed += (_, _) => appIcon.Dispose();
        }
        BackColor = Color.FromArgb(16, 25, 35);
        ForeColor = Color.FromArgb(237, 243, 249);
        WindowState = FormWindowState.Maximized;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new(760, 760);
        MinimumSize = new(440, 480);
        AutoScaleMode = AutoScaleMode.Dpi;
        var status = new Label { AutoSize = true, Text = startupError ?? "Empfangsseite wird geladen …", Padding = new(10) };
        if (startupError is not null)
        {
            status.MaximumSize = new(680, 0);
            Controls.Add(status);
            return;
        }

        var owner = new Uri(url);
        var transfer = new Uri(transferUrl ?? url);
        string? connectedOrigin = null;
        string? certificatePin = null;
        bool IsAppUrl(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.GetLeftPart(UriPartial.Authority) == owner.GetLeftPart(UriPartial.Authority) ||
             uri.GetLeftPart(UriPartial.Authority) == transfer.GetLeftPart(UriPartial.Authority) ||
             uri.GetLeftPart(UriPartial.Authority) == connectedOrigin);

        var webView = new WebView2
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            DefaultBackgroundColor = BackColor,
            CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OpenDropWindows", "WebView2")
            }
        };
        var home = new Button { Text = "Empfangsseite", AutoSize = true, Enabled = false };
        home.Click += (_, _) =>
        {
            connectedOrigin = null;
            certificatePin = null;
            webView.Source = owner;
        };
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("OpenDrop öffnen", null, (_, _) => ShowWindow());
        var receiveFromTray = trayMenu.Items.Add("Dateien empfangen", null, (_, _) =>
        {
            ShowWindow();
            home.PerformClick();
        });
        receiveFromTray.Enabled = false;
        home.EnabledChanged += (_, _) => receiveFromTray.Enabled = home.Enabled;
        trayMenu.Items.Add("Fenster ausblenden", null, (_, _) => Hide());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("OpenDrop beenden", null, (_, _) => Close());
        var tray = new NotifyIcon { Text = Text, Icon = Icon ?? SystemIcons.Application, ContextMenuStrip = trayMenu, Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        Disposed += (_, _) =>
        {
            tray.Dispose();
            trayMenu.Dispose();
        };
        var full = new Button { Text = "Vollbild", AutoSize = true };
        var fullScreen = false;
        void ToggleFullScreen()
        {
            fullScreen = !fullScreen;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = fullScreen ? FormBorderStyle.None : FormBorderStyle.Sizable;
            if (fullScreen) Bounds = Screen.FromControl(this).Bounds;
            else WindowState = FormWindowState.Maximized;
            full.Text = fullScreen ? "Vollbild beenden" : "Vollbild";
        }
        full.Click += (_, _) => ToggleFullScreen();
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.F11 || (fullScreen && e.KeyCode == Keys.Escape))
            {
                ToggleFullScreen();
                e.SuppressKeyPress = true;
            }
        };
        foreach (var button in new[] { home, full })
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Color.FromArgb(65, 83, 107);
            button.BackColor = Color.FromArgb(24, 39, 55);
            button.ForeColor = ForeColor;
        }
        var update = new Label { AutoSize = true, MaximumSize = new(470, 0), Text = "Suche nach Updates …",
            Padding = new(8, 7, 4, 0) };
        var install = new Button { Text = "Installieren", AutoSize = true, Visible = false, FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(39, 83, 119), ForeColor = ForeColor };
        UpdatePackage? package = null;
        var installing = false;
        FormClosing += (_, e) => e.Cancel = installing;
        var checkUpdate = new Button { Text = "Updates prüfen", AutoSize = true, FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(24, 39, 55), ForeColor = ForeColor };
        async Task CheckUpdatesAsync()
        {
            checkUpdate.Enabled = false;
            install.Visible = false;
            package = null;
            update.Text = "Suche nach Updates …";
            var result = await ReleaseUpdater.CheckAsync(closed.Token);
            if (!IsDisposed && !closed.IsCancellationRequested)
            {
                package = result.Package;
                update.Text = package is null ? result.Message : $"Version {package.Version.ToString(3)} bereit.";
                install.Visible = package is not null;
                checkUpdate.Enabled = true;
            }
        }
        checkUpdate.Click += async (_, _) => await CheckUpdatesAsync();
        install.Click += async (_, _) =>
        {
            if (package is not { } ready) return;
            installing = true;
            install.Enabled = checkUpdate.Enabled = false;
            update.Text = $"Installiere Version {ready.Version.ToString(3)} …";
            try
            {
                restartExecutable = await Task.Run(() => UpdateInstaller.Install(ready));
                installing = false;
                Close();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                update.Text = $"Installation fehlgeschlagen: {error.Message}";
            }
            finally
            {
                installing = false;
                if (!IsDisposed) install.Enabled = checkUpdate.Enabled = true;
            }
        };
        var toolbar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Padding = new(4) };
        toolbar.Controls.Add(home);
        toolbar.Controls.Add(full);
        toolbar.Controls.Add(status);
        toolbar.Controls.Add(checkUpdate);
        toolbar.Controls.Add(update);
        toolbar.Controls.Add(install);
        if (taskbarShortcut is not null)
        {
            var taskbar = new Button { Text = "Taskleisten-Starter", AutoSize = true };
            taskbar.Click += (_, _) =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{taskbarShortcut}\""); }
                catch (System.ComponentModel.Win32Exception) { update.Text = "Der Taskleisten-Starter konnte nicht angezeigt werden."; }
            };
            toolbar.Controls.Add(taskbar);
        }
        var version = typeof(DesktopWindow).Assembly.GetName().Version!.ToString(3);
        var versionInfo = new Label
        {
            Text = $"Version {version}", AutoSize = true, Padding = new(10, 7, 6, 0)
        };
        toolbar.Controls.Add(versionInfo);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        layout.Controls.Add(toolbar, 0, 0);
        layout.Controls.Add(webView, 0, 1);

        Controls.Add(layout);

        Shown += async (_, _) =>
        {
            var updateTask = CheckUpdatesAsync();
            try
            {
                await webView.EnsureCoreWebView2Async();
                if (IsDisposed || closed.IsCancellationRequested) return;
                webView.CoreWebView2.WebMessageReceived += async (_, e) =>
                {
                    if (e.Source != owner.AbsoluteUri) return;
                    string value;
                    try { value = e.TryGetWebMessageAsString(); }
                    catch (ArgumentException) { return; }
                    if (value.StartsWith("receipt:", StringComparison.Ordinal))
                    {
                        var path = inbox?.GetReceiptPath(value[8..]);
                        if (path is not null && File.Exists(path))
                            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
                        else status.Text = "Die empfangene Datei wurde verschoben oder gelöscht.";
                        return;
                    }
                    if (value.StartsWith("quick-share-send:", StringComparison.Ordinal))
                    {
                        var id = value[17..];
                        if (quickShare?.CanSend(id) != true) return;
                        using var picker = new OpenFileDialog { Title = "Datei für Quick Share auswählen" };
                        if (picker.ShowDialog(this) == DialogResult.OK && !quickShare.Send(id, picker.FileName))
                            status.Text = "Das Quick-Share-Gerät ist nicht mehr erreichbar.";
                        return;
                    }
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var invitation) ||
                        invitation.Scheme != Uri.UriSchemeHttps || invitation.UserInfo.Length != 0 ||
                        invitation.AbsolutePath != "/" || invitation.Query.Length != 0 ||
                        !System.Text.RegularExpressions.Regex.IsMatch(invitation.Fragment, @"\A#pair=[0-9A-F]{64}(?:&pin=[0-9A-F]{64})?\z"))
                        return;
                    try { await webView.CoreWebView2.ClearServerCertificateErrorActionsAsync(); }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        status.Text = "Die Zertifikatprüfung konnte nicht vorbereitet werden.";
                        return;
                    }
                    if (IsDisposed) return;
                    var fragment = invitation.Fragment.Split("&pin=", 2, StringSplitOptions.None);
                    certificatePin = fragment.Length == 2 ? fragment[1] : null;
                    connectedOrigin = invitation.GetLeftPart(UriPartial.Authority);
                    webView.CoreWebView2.Navigate(invitation.AbsoluteUri);
                };
                webView.CoreWebView2.ServerCertificateErrorDetected += (_, e) =>
                {
                    if (certificatePin is null || !Uri.TryCreate(e.RequestUri, UriKind.Absolute, out var request) ||
                        request.GetLeftPart(UriPartial.Authority) != connectedOrigin)
                        return;

                    try
                    {
                        using var candidate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
                            e.ServerCertificate.ToPemEncoding());
                        if (candidate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256) == certificatePin)
                            e.Action = Microsoft.Web.WebView2.Core.CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
                    }
                    catch (System.Security.Cryptography.CryptographicException) { }
                };
                webView.CoreWebView2.NavigationStarting += (_, e) => e.Cancel = !IsAppUrl(e.Uri);
                webView.CoreWebView2.NewWindowRequested += (_, e) =>
                {
                    e.Handled = true;
                    if (IsAppUrl(e.Uri)) webView.CoreWebView2.Navigate(e.Uri);
                };
                webView.NavigationCompleted += (_, e) => status.Text =
                    e.IsSuccess ? "" : $"Die Seite konnte nicht geladen werden ({e.WebErrorStatus}).";
                home.Enabled = true;
                webView.Source = owner;
            }
            catch (Exception error)
            {
                if (!IsDisposed && !closed.IsCancellationRequested)
                    status.Text = $"WebView2 konnte nicht gestartet werden ({error.GetType().Name}).";
            }

            await updateTask;
        };
        FormClosed += (_, _) => closed.Cancel();
    }

    public static void RememberQuickLaunch()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenDropWindows");
        var path = Path.Combine(directory, "quick-launch-path.txt");
        var temporary = path + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, Application.ExecutablePath, new System.Text.UnicodeEncoding(false, false));
            File.Move(temporary, path, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static Task<string?> ShowAsync(string url, string? startupError = null,
        string? transferUrl = null, bool startHidden = false, Action<Func<bool>>? registerWindow = null, Inbox? inbox = null, QuickShareReceiver? quickShare = null, bool prepareTaskbarLauncher = false)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                _ = SetCurrentProcessExplicitAppUserModelID("OpenDrop.Windows");
                var taskbarShortcut = prepareTaskbarLauncher ? TaskbarLauncher.Prepare(Application.ExecutablePath) : null;
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                using var window = new DesktopWindow(url, startupError, transferUrl, inbox, quickShare, taskbarShortcut);
                if (registerWindow is not null)
                {
                    _ = window.Handle;
                    registerWindow(() =>
                    {
                        try
                        {
                            window.BeginInvoke(window.ShowWindow);
                            return true;
                        }
                        catch (InvalidOperationException) { return false; }
                    });
                }
                if (startHidden)
                {
                    using var context = new ApplicationContext();
                    window.FormClosed += (_, _) => context.ExitThread();
                    _ = window.Handle;
                    Application.Run(context);
                }
                else Application.Run(window);
                completion.SetResult(window.restartExecutable);
            }
            catch (Exception error) { completion.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
