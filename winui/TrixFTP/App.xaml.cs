using Microsoft.UI.Xaml;

namespace TrixFTP;

public partial class App : Application
{
    public static MainWindow? Window { get; private set; }
    private static readonly string CrashLog = Path.Combine(Path.GetTempPath(), "trixftp-winui-crash.log");

    public static void LogException(string where, Exception ex)
    {
        try { File.AppendAllText(CrashLog, $"[{DateTime.Now:HH:mm:ss}] {where}: {ex}\n\n"); } catch { }
    }

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(CrashLog, $"[{DateTime.Now:HH:mm:ss}] Unhandled: {e.Exception}\n\n"); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(CrashLog, $"[{DateTime.Now:HH:mm:ss}] Domain: {e.ExceptionObject}\n\n"); } catch { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Window = new MainWindow();
            Window.Activate();
        }
        catch (Exception ex)
        {
            LogException("OnLaunched", ex);
            throw;
        }
    }
}
