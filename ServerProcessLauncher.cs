using System.Diagnostics;
using System.IO;
using System.Text;

namespace Pdf2zh.Launcher;

internal static class ServerProcessLauncher
{
    internal static ManagedServerProcess Start(string directory, Action<Process, string?> onOutput, Action<string> log)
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
        }
        catch
        {
            process.Dispose();
            throw;
        }
        JobObject? job = null;
        try
        {
            job = new JobObject();
            if (!job.TryAssign(process))
            {
                job.Dispose();
                job = null;
                log("无法将 Server 进程加入作业对象，启动器意外退出时可能残留子进程。");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            job?.Dispose();
            job = null;
            log("无法创建 Server 作业对象：" + ex.Message);
        }
        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            job?.Dispose();
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            process.Dispose();
            throw;
        }
        return new ManagedServerProcess(process, job);
    }
}

internal sealed class ManagedServerProcess : IDisposable
{
    private int disposed;

    internal ManagedServerProcess(Process wrapper, JobObject? job)
    {
        Wrapper = wrapper;
        Job = job;
    }

    internal Process Wrapper { get; }
    private JobObject? Job { get; }

    internal bool HasExited
    {
        get { try { return Wrapper.HasExited; } catch (InvalidOperationException) { return true; } }
    }

    internal int ExitCode
    {
        get { try { return Wrapper.ExitCode; } catch (InvalidOperationException) { return -1; } }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        Job?.Dispose();
        Wrapper.Dispose();
    }
}
