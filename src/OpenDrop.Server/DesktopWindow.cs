using Microsoft.Web.WebView2.WinForms;
using System.Windows.Forms;

internal sealed class DesktopWindow : Form
{
    private readonly CancellationTokenSource closed = new();
    private string? restartExecutable;
    private sealed record SentUpload(string Name, long Bytes);
    private Action<string?, bool>? selectSendFile;

    public DesktopWindow(string url, string? startupError, string? transferUrl, Inbox? inbox, QuickShareReceiver? quickShare, string? taskbarShortcut,
        string? receiveFolder, string? folderPreference, string? initialSendFile, BrowserCertificate? browserCertificate, bool browserTls, string? browserTlsError)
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
        void GoHome()
        {
            connectedOrigin = null;
            certificatePin = null;
            webView.Source = owner;
        }
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("OpenDrop öffnen", null, (_, _) => ShowWindow());
        var receiveFromTray = trayMenu.Items.Add("Dateien empfangen", null, (_, _) =>
        {
            ShowWindow();
            GoHome();
        });
        receiveFromTray.Enabled = false;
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
        UpdatePackage? package = null;
        var installing = false;
        var checking = false;
        var checkedOnce = false;
        var updateMessage = "";
        var version = typeof(DesktopWindow).Assembly.GetName().Version!.ToString(3);
        FormClosing += (_, e) => { if (installing) e.Cancel = true; };
        Controls.Add(webView);

        var pendingSendFile = initialSendFile;
        void SendFileSelection(bool navigate)
        {
            if (webView.CoreWebView2 is { } view && view.Source == owner.AbsoluteUri)
                view.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "explorer-send-file", name = Path.GetFileName(pendingSendFile), navigate
                }));
        }
        selectSendFile = (file, navigate) =>
        {
            pendingSendFile = file;
            SendFileSelection(navigate);
            if (webView.CoreWebView2 is { } view && view.Source != owner.AbsoluteUri) GoHome();
        };

        void SendSettings()
        {
            if (IsDisposed || closed.IsCancellationRequested || webView.Source != owner) return;
            webView.CoreWebView2.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new
            {
                version, receiveFolder, canChooseFolder = folderPreference is not null,
                browserTls, browserTlsError, browserTlsAvailable = browserCertificate is not null,
                browserTlsEnabled = browserCertificate?.Enabled == true,
                hasTaskbarStarter = taskbarShortcut is not null,
                checking, installing, canInstall = package is not null, updateMessage
            }));
        }

        void Notify(string message)
        {
            if (webView.Source == owner)
                webView.CoreWebView2.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new { notice = message }));
            else MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        async Task CheckUpdatesAsync()
        {
            if (checking || installing) return;
            checkedOnce = checking = true;
            package = null;
            updateMessage = "Suche nach Updates …";
            SendSettings();
            var result = await ReleaseUpdater.CheckAsync(closed.Token);
            if (IsDisposed || closed.IsCancellationRequested) return;
            package = result.Package;
            updateMessage = package is null ? result.Message : $"Version {package.Version.ToString(3)} bereit.";
            checking = false;
            SendSettings();
        }

        async Task InstallUpdateAsync()
        {
            if (package is not { } ready || installing || checking) return;
            installing = true;
            updateMessage = $"Installiere Version {ready.Version.ToString(3)} …";
            SendSettings();
            try
            {
                restartExecutable = await Task.Run(() => UpdateInstaller.Install(ready));
                installing = false;
                Close();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                updateMessage = $"Installation fehlgeschlagen: {error.Message}";
            }
            finally
            {
                installing = false;
                SendSettings();
            }
        }

        void ChooseReceiveFolder()
        {
            if (folderPreference is null || installing) return;
            using var picker = new FolderBrowserDialog
            {
                Description = "Empfangsordner auswählen",
                UseDescriptionForTitle = true,
                SelectedPath = receiveFolder ?? WindowsDownloads.GetPath()
            };
            if (picker.ShowDialog(this) != DialogResult.OK ||
                string.Equals(picker.SelectedPath, receiveFolder, StringComparison.OrdinalIgnoreCase)) return;
            if (MessageBox.Show(this, "OpenDrop neu starten und den ausgewählten Empfangsordner verwenden?",
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try
            {
                ReceiveFolderPreference.Save(folderPreference, picker.SelectedPath);
                restartExecutable = Application.ExecutablePath;
                Close();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Notify("Der Empfangsordner konnte nicht gespeichert werden.");
            }
        }

        Shown += async (_, _) =>
        {
            try
            {
                await webView.EnsureCoreWebView2Async();
                if (IsDisposed || closed.IsCancellationRequested) return;
                webView.CoreWebView2.WebMessageReceived += async (_, e) =>
                {
                    string value;
                    try { value = e.TryGetWebMessageAsString(); }
                    catch (ArgumentException) { return; }
                    if (value == "home" && IsAppUrl(e.Source))
                    {
                        GoHome();
                        return;
                    }
                    if (value.StartsWith("upload-sent:", StringComparison.Ordinal) && value.Length < 4096 &&
                        connectedOrigin is not null && Uri.TryCreate(e.Source, UriKind.Absolute, out var source) &&
                        source.GetLeftPart(UriPartial.Authority) == connectedOrigin && source.AbsolutePath == "/")
                    {
                        try
                        {
                            var upload = System.Text.Json.JsonSerializer.Deserialize<SentUpload>(value[12..],
                                System.Text.Json.JsonSerializerOptions.Web);
                            if (upload is { Name: { } name, Bytes: >= 0 and <= 100L * 1024 * 1024 } && Inbox.IsValidName(name))
                                inbox?.RecordOutgoing(name, upload.Bytes, TransferMethod.Lan);
                        }
                        catch (System.Text.Json.JsonException) { }
                        return;
                    }
                    if (e.Source != owner.AbsoluteUri) return;
                    switch (value)
                    {
                        case "settings-init":
                            SendSettings();
                            if (pendingSendFile is not null) SendFileSelection(true);
                            if (!checkedOnce) await CheckUpdatesAsync();
                            return;
                        case "settings-update-check":
                            await CheckUpdatesAsync();
                            return;
                        case "settings-update-install":
                            await InstallUpdateAsync();
                            return;
                        case "explorer-send-clear":
                            pendingSendFile = null;
                            SendFileSelection(false);
                            return;
                        case "settings-browser-https":
                            if (browserCertificate is null) return;
                            try
                            {
                                if (browserCertificate.Enabled)
                                    browserCertificate.Disable();
                                else
                                {
                                    browserCertificate.Enable();
                                    System.Diagnostics.Process.Start("explorer.exe", browserCertificate.Folder);
                                }
                                SendSettings();
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                or System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception
                                or ArgumentException)
                            {
                                SendSettings();
                                Notify("Die Einrichtung konnte nicht vollständig abgeschlossen werden: " + error.Message);
                            }
                            return;
                        case "settings-browser-certificates":
                            if (browserCertificate is not null && Directory.Exists(browserCertificate.Folder))
                                try { System.Diagnostics.Process.Start("explorer.exe", browserCertificate.Folder); }
                                catch (System.ComponentModel.Win32Exception) { Notify("Der Zertifikatsordner konnte nicht geöffnet werden."); }
                            return;
                        case "settings-folder":
                            ChooseReceiveFolder();
                            return;
                        case "settings-taskbar":
                            if (taskbarShortcut is not null)
                                try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{taskbarShortcut}\""); }
                                catch (System.ComponentModel.Win32Exception) { Notify("Der Taskleisten-Starter konnte nicht angezeigt werden."); }
                            return;
                    }
                    if (value.StartsWith("receipt:", StringComparison.Ordinal))
                    {
                        var path = inbox?.GetReceiptPath(value[8..]);
                        if (path is not null && File.Exists(path))
                            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
                        else Notify("Die empfangene Datei wurde verschoben oder gelöscht.");
                        return;
                    }
                    if (value.StartsWith("quick-share-send:", StringComparison.Ordinal))
                    {
                        var id = value[17..];
                        if (quickShare?.CanSend(id) != true) return;
                        if (pendingSendFile is { } selected)
                        {
                            if (!File.Exists(selected))
                                Notify("Die ausgewählte Datei wurde verschoben oder gelöscht.");
                            else if (!quickShare.Send(id, selected))
                            {
                                Notify("Das Quick-Share-Gerät ist nicht mehr erreichbar.");
                                return;
                            }
                            pendingSendFile = null;
                            SendFileSelection(false);
                            return;
                        }
                        using var picker = new OpenFileDialog { Title = "Datei für Quick Share auswählen" };
                        if (picker.ShowDialog(this) == DialogResult.OK && !quickShare.Send(id, picker.FileName))
                            Notify("Das Quick-Share-Gerät ist nicht mehr erreichbar.");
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
                        Notify("Die Zertifikatprüfung konnte nicht vorbereitet werden.");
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
                webView.NavigationCompleted += (_, e) =>
                {
                    if (!e.IsSuccess) Notify($"Die Seite konnte nicht geladen werden ({e.WebErrorStatus}).");
                };
                receiveFromTray.Enabled = true;
                webView.Source = owner;
            }
            catch (Exception error)
            {
                if (!IsDisposed && !closed.IsCancellationRequested)
                {
                    status.Text = $"WebView2 konnte nicht gestartet werden ({error.GetType().Name}).";
                    webView.Visible = false;
                    Controls.Add(status);
                }
            }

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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemInformation.HighContrast) return;

        const int useImmersiveDarkMode = 20;
        const int captionColor = 35;
        const int captionTextColor = 36;
        var enabled = 1;
        _ = DwmSetWindowAttribute(Handle, useImmersiveDarkMode, in enabled, sizeof(int));
        var background = ColorTranslator.ToWin32(Color.FromArgb(24, 24, 33));
        var foreground = ColorTranslator.ToWin32(Color.FromArgb(245, 242, 250));
        _ = DwmSetWindowAttribute(Handle, captionColor, in background, sizeof(int));
        _ = DwmSetWindowAttribute(Handle, captionTextColor, in foreground, sizeof(int));
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    private void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static Task<string?> ShowAsync(string url, string? startupError = null,
        string? transferUrl = null, bool startHidden = false, Action<Func<bool>>? registerWindow = null, Inbox? inbox = null, QuickShareReceiver? quickShare = null, bool prepareTaskbarLauncher = false, string? receiveFolder = null, string? folderPreference = null,
        string? initialSendFile = null, Action<Func<string, bool>>? registerFileSender = null,
        BrowserCertificate? browserCertificate = null, bool browserTls = false, string? browserTlsError = null)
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
                using var window = new DesktopWindow(url, startupError, transferUrl, inbox, quickShare, taskbarShortcut, receiveFolder, folderPreference, initialSendFile,
                    browserCertificate, browserTls, browserTlsError);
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
                if (registerFileSender is not null)
                {
                    _ = window.Handle;
                    registerFileSender(file =>
                    {
                        try
                        {
                            window.BeginInvoke(() =>
                            {
                                window.ShowWindow();
                                window.selectSendFile?.Invoke(file, true);
                            });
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
