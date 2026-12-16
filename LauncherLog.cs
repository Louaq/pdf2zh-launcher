using System.IO;
using System.Text;

namespace Pdf2zh.Launcher;

internal sealed class LauncherLog : IDisposable
{
    private readonly object sync = new();
    private StreamWriter? writer;

    internal LauncherLog(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"launcher-{DateTime.Now:yyyyMMdd}.log");
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            writer = null;
        }
    }

    internal void Write(string message)
    {
        lock (sync)
        {
            if (writer is null)
                return;
            try { writer.WriteLine($"[{DateTimeOffset.Now:O}] {message}"); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            writer?.Dispose();
            writer = null;
        }
    }
}
