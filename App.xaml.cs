using System.IO;
using System.Windows;

namespace CleanMonitor;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ev) =>
        {
            Log(ev.Exception);
            ev.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => Log(ev.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ev) => Log(ev.Exception);

        // The user already granted sensor access on a previous run: relaunch elevated
        // and skip this instance entirely, so the permission modal never re-appears.
        // StartupUri was removed so this decision happens before any window is shown.
        if (!CleanMonitor.MainWindow.IsElevated() && CleanMonitor.MainWindow.Granted())
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    System.Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
                Shutdown();
                return;
            }
            catch { /* UAC denied: fall through and show the window so the modal can retry */ }
        }
        new MainWindow().Show();
    }

    private static void Log(Exception ex)
    {
        try
        {
            var p = Path.Combine(Path.GetTempPath(), "cleanmonitor_wpf_err.log");
            lock (Hardware.LogSync)   // Hardware.Log appends to the same file from the poll thread
            {
                try
                {
                    var fi = new FileInfo(p);
                    if (fi.Exists && fi.Length > (1 << 20))   // keep the log bounded across restarts
                    {
                        var all = File.ReadAllText(p);
                        var cut = all[^(1 << 19)..];
                        var nl = cut.IndexOf('\n');
                        if (nl >= 0) cut = cut.Substring(nl + 1);   // don't keep a half-written line
                        File.WriteAllText(p, cut);
                    }
                }
                catch { }
                File.AppendAllText(p, (ex?.ToString() ?? "unknown") + "\n----\n");
            }
        }
        catch { }
    }
}