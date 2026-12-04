using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Lumi;

public partial class App : System.Windows.Application
{
    // A separate data folder (testing) gets its own instance, so it can run next to the real app.
    private static readonly string InstanceName = Environment.GetEnvironmentVariable("LUMI_DATA") is { Length: > 0 }
        ? "Lumi.SingleInstance.Test"
        : "Lumi.SingleInstance";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Never let one failing button close the app: log it, tell the user gently, keep going.
        DispatcherUnhandledException += OnDispatcherError;
        TaskScheduler.UnobservedTaskException += (_, args) => { Log(args.Exception); args.SetObserved(); };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log(args.ExceptionObject as Exception);

        _instanceMutex = new Mutex(true, InstanceName, out var isFirst);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
        if (!isFirst)
        {
            // Already running (maybe hidden in the tray): bring that one to the front instead of opening a copy.
            _showSignal.Set();
            Shutdown();
            return;
        }

        WebHost.MigrateLegacyData();

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        var signal = _showSignal;
        var listener = new Thread(() =>
        {
            while (signal.WaitOne())
                Dispatcher.BeginInvoke(window.BringToFront);
        })
        { IsBackground = true, Name = "Lumi show listener" };
        listener.Start();
    }

    private void OnDispatcherError(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log(e.Exception);
        e.Handled = true;
        try { (MainWindow as MainWindow)?.ShowToast("Ops, qualcosa non è andato: riprova"); } catch { /* window closing */ }
    }

    /// <summary>Small local error log (never sent anywhere): %LOCALAPPDATA%\Lumi\errors.log</summary>
    public static void Log(Exception? error)
    {
        if (error is null) return;
        try
        {
            Directory.CreateDirectory(WebHost.DataRoot);
            var path = Path.Combine(WebHost.DataRoot, "errors.log");
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {error}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never fail the app.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _instanceMutex?.ReleaseMutex(); } catch { /* not owned */ }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
