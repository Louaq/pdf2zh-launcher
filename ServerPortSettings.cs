using System.Globalization;
using System.IO;

namespace Pdf2zh.Launcher;

internal static class ServerPortSettings
{
    internal static bool TryParse(string text, out int port) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    internal static int? Read(string directory)
    {
        string text;
        try
        {
            text = File.ReadAllText(Path.Combine(directory, "launcher-port.txt"));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        if (!TryParse(text, out var port))
            throw new InvalidDataException("端口设置无效，请输入 1 到 65535，或留空使用自动端口。");
        return port;
    }

    internal static async Task SaveAsync(string directory, int? port, CancellationToken cancellation)
    {
        using var lease = ManagedServer.AcquireLock();
        if (await ServerDiscovery.DiscoverAsync(directory, cancellation, bundledOnly: true).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("请先停止内置 Server，再保存端口设置。");
        cancellation.ThrowIfCancellationRequested();

        var path = Path.Combine(directory, "launcher-port.txt");
        if (port is not { } number)
        {
            File.Delete(path);
            return;
        }
        if (ServerListener.IsPortListening(number))
            throw new InvalidOperationException($"端口 {number} 已被占用，请换一个端口或使用自动端口。");

        var temporary = path + ".tmp";
        File.WriteAllText(temporary, number.ToString(CultureInfo.InvariantCulture));
        File.Move(temporary, path, overwrite: true);
    }
}
