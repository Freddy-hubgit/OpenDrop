using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            var directory = AppDomain.CurrentDomain.BaseDirectory;
            var target = File.ReadAllText(Path.Combine(directory, "taskbar-launch-path.txt"), Encoding.UTF8).Trim();
            if (!Path.IsPathRooted(target) || !File.Exists(target) ||
                !string.Equals(Path.GetFileName(target), "OpenDrop.Windows.exe", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException("OpenDrop.Windows.exe");
            if (args.Length != 0 && (args.Length != 1 || !File.Exists(args[0])))
            {
                MessageBox.Show("Bitte wähle genau eine Datei aus.", "OpenDrop Windows");
                return;
            }
            Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = false,
                Arguments = args.Length == 1 ? "--send-file \"" + Path.GetFullPath(args[0]) + "\"" : "",
                WorkingDirectory = Path.GetDirectoryName(target)
            });
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is UnauthorizedAccessException ||
                  error is System.ComponentModel.Win32Exception || error is ArgumentException)) throw;
            MessageBox.Show("Öffne OpenDrop einmal direkt, damit der Taskleisten-Starter eingerichtet wird.",
                "OpenDrop Windows", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
