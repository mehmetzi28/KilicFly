using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace KilicFly.App;

public partial class App : Application
{
    /// <summary>Every unhandled error is appended here, so a crash can be diagnosed after the fact.</summary>
    public static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KilicFly", "crash.log");

    private static Mutex? _onlyOne;

    protected override void OnStartup(StartupEventArgs e)
    {
        // The app speaks English, so its numbers and dates do too. With the Windows region, half the screen would
        // show 1.250 and the other half 1,250.
        var english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = english;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = english;

        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log("AppDomain", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log("Task", a.Exception); a.SetObserved(); };

        // Two copies would both record the same flight and both fly your company's aircraft.
        _onlyOne = new Mutex(true, @"Local\KilicFly.App", out var first);
        if (!first)
        {
            MessageBox.Show("KilicFly is already running.", "KilicFly", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private bool _showingError;

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("UI", e.Exception);
        e.Handled = true; // keep the app alive; the flight in progress can continue
        if (_showingError) return; // the live numbers refresh four times a second: one box is enough
        _showingError = true;
        try
        {
            MessageBox.Show($"Something went wrong:\n\n{e.Exception.GetBaseException().Message}\n\nDetails were saved to {CrashLogPath}",
                "KilicFly", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _showingError = false; }
        // Without a window the app would keep running unseen, and block the next start.
        if (MainWindow is not { IsLoaded: true }) Shutdown(1);
    }

    public static void Log(string source, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            File.AppendAllText(CrashLogPath, $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} [{source}]{Environment.NewLine}{ex}{Environment.NewLine}");
        }
        catch
        {
            // Never let logging itself crash the app.
        }
    }
}
