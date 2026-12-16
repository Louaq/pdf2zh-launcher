using System.IO;
using System.Text;

namespace Pdf2zh.Launcher;

internal sealed class LauncherLog : IDisposable
{
    private const int MaxLogBytes = 5 * 1024 * 1024;
    private const int BackupCount = 3;

    private readonly object sync = new();
    private readonly string path;
    private StreamWriter? writer;
    private long currentSize;

    internal LauncherLog(string directory)
    {
        path = Path.Combine(directory, $"launcher-{DateTime.Now:yyyyMMdd}.log");
        try
        {
            Directory.CreateDirectory(directory);
            OpenWriter();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            writer = null;
        }
    }

    private void OpenWriter()
    {
        try
        {
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            currentSize = stream.Length;
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            writer = null;
        }
    }

    private void Rotate()
    {
        try
        {
            writer?.Dispose();
            writer = null;
            var oldest = path + "." + BackupCount;
            if (File.Exists(oldest))
                File.Delete(oldest);
            for (var index = BackupCount - 1; index >= 1; index--)
            {
                var source = path + "." + index;
                if (File.Exists(source))
                    File.Move(source, path + "." + (index + 1), overwrite: true);
            }
            if (File.Exists(path))
                File.Move(path, path + ".1", overwrite: true);
            OpenWriter();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            writer = null;
        }
    }

    private static string FitMessage(string message, int maxBytes)
    {
        if (maxBytes <= 0)
            return "";
        if (Encoding.UTF8.GetByteCount(message) <= maxBytes)
            return message;
        var low = 0;
        var high = message.Length;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (Encoding.UTF8.GetByteCount(message.AsSpan(0, middle)) <= maxBytes)
                low = middle;
            else
                high = middle - 1;
        }
        return message[..low];
    }

    internal void Write(string message)
    {
        lock (sync)
        {
            if (writer is null)
                return;
            try
            {
                var stamp = $"[{DateTimeOffset.Now:O}] ";
                var newline = Environment.NewLine;
                var line = $"{stamp}{message}{newline}";
                var bytes = Encoding.UTF8.GetByteCount(line);
                if (bytes > MaxLogBytes)
                {
                    var budget = MaxLogBytes - Encoding.UTF8.GetByteCount(stamp) - Encoding.UTF8.GetByteCount(newline);
                    line = $"{stamp}{FitMessage(message, budget)}{newline}";
                    bytes = Encoding.UTF8.GetByteCount(line);
                }
                if (currentSize > 0 && currentSize + bytes > MaxLogBytes)
                    Rotate();
                if (writer is null)
                    return;
                writer.Write(line);
                currentSize += bytes;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException) { }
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
