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
        window = new MainWindow();
        window.Activate();
    }
}
