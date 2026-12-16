using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Pdf2zh.Launcher;

internal static class ServerListener
{
    private const int AddressFamilyIPv4 = 2;
    private const int TcpTableOwnerPidListener = 3;
    private const uint InsufficientBuffer = 122;
    private const int TcpRowSize = 24;
    private const uint Loopback = 0x0100007F;

    internal static string DiscoveryPath
    {
        get
        {
            var path = Environment.GetEnvironmentVariable("ZOTERO_PDF2ZH_PORT_FILE")?.Trim();
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(path))
                return Path.Combine(profile, ".zotero-pdf2zh", "server-port.json");
            if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal))
                return Path.Combine(profile, path[2..]);
            return Path.GetFullPath(path, ManagedServer.DirectoryPath);
        }
    }

    internal static Process? Open(int port)
    {
        var listenerPid = ListeningProcessId(port);
        if (listenerPid is null)
            return null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(DiscoveryPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException("无法读取 Server 发现记录，不能确认要停止的进程。", ex);
        }

        using (document)
        {
            var discovery = document.RootElement;
            if (discovery.ValueKind != JsonValueKind.Object ||
                !discovery.TryGetProperty("port", out var portElement) || !portElement.TryGetInt32(out var publishedPort) ||
                publishedPort != port ||
                !discovery.TryGetProperty("pid", out var pidElement) || !pidElement.TryGetInt32(out var publishedPid) ||
                publishedPid != listenerPid ||
                !discovery.TryGetProperty("updatedAt", out var updatedElement) ||
                !updatedElement.TryGetDateTimeOffset(out var published))
                throw new InvalidOperationException("监听端口与 Server 发现记录不一致，无法确认要停止的进程。");

            var process = Process.GetProcessById(listenerPid.Value);
            try
            {
                if (!process.ProcessName.Equals("python", StringComparison.OrdinalIgnoreCase) ||
                    process.StartTime.ToUniversalTime() >= published.UtcDateTime.AddSeconds(1) ||
                    ListeningProcessId(port) != process.Id)
                    throw new InvalidOperationException("监听进程已变化，请刷新连接后重试。");

                return process;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
    }

    private static int? ListeningProcessId(int port)
    {
        var size = 0;
        var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AddressFamilyIPv4, TcpTableOwnerPidListener, 0);
        if (result != InsufficientBuffer)
            throw new Win32Exception((int)result);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, AddressFamilyIPv4, TcpTableOwnerPidListener, 0);
                if (result == InsufficientBuffer)
                    continue;
                if (result != 0)
                    throw new Win32Exception((int)result);

                var count = Marshal.ReadInt32(buffer);
                int? wildcard = null;
                for (var index = 0; index < count; index++)
                {
                    // MIB_TCPROW_OWNER_PID stores the port in the first two network-order bytes.
                    var row = IntPtr.Add(buffer, sizeof(int) + index * TcpRowSize);
                    var address = unchecked((uint)Marshal.ReadInt32(row, 4));
                    var localPort = (Marshal.ReadByte(row, 8) << 8) | Marshal.ReadByte(row, 9);
                    if (localPort != port)
                        continue;
                    if (address == Loopback)
                        return Marshal.ReadInt32(row, 20);
                    if (address == 0)
                        wildcard = Marshal.ReadInt32(row, 20);
                }
                return wildcard;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new Win32Exception((int)result);
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr buffer, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool sort, int addressFamily, int tableClass, uint reserved);
}
