using System.IO;
using Microsoft.UI.Xaml;

namespace Pdf2zh.Launcher;

public partial class App : Application
{
    private MainWindow? window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            try
            {
                Directory.CreateDirectory(LauncherConfig.LogDirectory);
                var path = Path.Combine(LauncherConfig.LogDirectory, "launcher-crash.log");
                File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {args.Message}{Environment.NewLine}{args.Exception}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (window is { } existing)
        {
            existing.ShowLauncherWindow();
            return;
        }

        LauncherInstance instance;
        try
        {
            instance = new LauncherInstance();
        }
        catch (UnauthorizedAccessException)
        {
            Exit();
            return;
        }

        try
        {
            if (!instance.TryAcquire())
            {
                instance.Dispose();
                Exit();
                return;
            }

            var launcher = new MainWindow();
            window = launcher;
            var dispatcher = launcher.DispatcherQueue;
            instance.ListenForActivation(() => dispatcher.TryEnqueue(() => launcher.ShowLauncherWindow()));
            launcher.Closed += (_, _) =>
            {
                window = null;
                instance.Dispose();
            };
            launcher.Activate();
        }
        catch
        {
            instance.Dispose();
            throw;
        }
    }
}
