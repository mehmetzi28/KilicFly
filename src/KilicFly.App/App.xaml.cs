using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace KilicFly.App;

public partial class App : Application
{
    /// <summary>Every unhandled error is appended here, so a crash can be diagnosed after the fact.</summary>
    public static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KilicFly", "crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log("AppDomain", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log("Task", a.Exception); a.SetObserved(); };
        base.OnStartup(e);
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("UI", e.Exception);
        e.Handled = true; // keep the app alive; the flight in progress can continue
        MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}\n\nDetails were saved to {CrashLogPath}",
            "KilicFly", MessageBoxButton.OK, MessageBoxImage.Error);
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
