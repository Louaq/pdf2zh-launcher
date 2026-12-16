using System.Diagnostics;
using System.IO;
using System.Text;

namespace Pdf2zh.Launcher;

internal static class ServerProcessLauncher
{
    internal static Process Start(string directory, Action<Process, string?> onOutput)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Start-Pdf2zhServer.ps1");
        if (!File.Exists(script))
            throw new FileNotFoundException("缺少 Start-Pdf2zhServer.ps1。请保留发布目录中的全部文件。");

        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            start.ArgumentList.Add(argument);

        var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => onOutput(process, e.Data);
        process.ErrorDataReceived += (_, e) => onOutput(process, e.Data);
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }
}
