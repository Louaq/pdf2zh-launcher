using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Pdf2zh.Launcher;

internal static class ServerDiscovery
{
    private static readonly HttpClient Http = LauncherHttp.Discovery;

    internal readonly record struct Connection(ServerEndpoint Endpoint, ServerListener.Identity Listener);

    internal static async Task<Connection?> ConnectAsync(string directory, ManagedServerProcess? owner,
        CancellationToken cancellation)
    {
        var probes = CandidatePorts(directory).Select(async port =>
        {
            if (ServerListener.Identify(port, owner) is not { } listener)
                return (Connection?)null;
            var endpoint = await ProbeAsync(port, cancellation).ConfigureAwait(false);
            return endpoint is { } found && ServerListener.Identify(port) == listener
                ? new Connection(found, listener)
                : (Connection?)null;
        });
        var results = await Task.WhenAll(probes).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return results.FirstOrDefault(connection => connection.HasValue);
    }

    internal static async Task<ServerEndpoint?> RefreshAsync(Connection connection, CancellationToken cancellation)
    {
        var port = connection.Endpoint.Address.Port;
        if (ServerListener.Identify(port) != connection.Listener)
            return null;
        var endpoint = await ProbeAsync(port, cancellation).ConfigureAwait(false);
        return ServerListener.Identify(port) == connection.Listener ? endpoint : null;
    }

    internal static async Task<ServerEndpoint?> DiscoverAsync(string directory, CancellationToken cancellation,
        bool bundledOnly = false)
    {
        var ports = CandidatePorts(directory);
        var probes = ports.Select(port => ProbeAsync(port, cancellation)).ToArray();
        var results = await Task.WhenAll(probes).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        foreach (var result in results)
        {
            if (result is { } found && (!bundledOnly || found.IsBundled))
                return result;
        }
        return null;
    }

    private static async Task<ServerEndpoint?> ProbeAsync(int port, CancellationToken cancellation)
    {
        var uri = new Uri($"http://127.0.0.1:{port}/");
        try
        {
            using var response = await Http.GetAsync(new Uri(uri, "health"), cancellation).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);
            var root = document.RootElement;
            if (ReadString(root, "status") == "ok" &&
                ReadString(root, "message") == "PDF2zh Server is running" &&
                ReadString(root, "version") is not null)
                return new ServerEndpoint(uri, ReadString(root, "startupStatus"), ReadString(root, "outputDir"));
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested &&
                                   (ex is HttpRequestException or JsonException or OperationCanceledException or IOException))
        {
            // No compatible server answered at this port.
        }
        return null;
    }

    private static IEnumerable<int> CandidatePorts(string directory)
    {
        try
        {
            if (ServerPortSettings.Read(directory) is { } port)
                return new[] { port };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The command-line launcher reports override errors when starting.
        }

        var ports = new List<int>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(ServerListener.DiscoveryPath));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("port", out var port) &&
                port.ValueKind == JsonValueKind.Number && port.TryGetInt32(out var value) &&
                value is >= 1 and <= 65535)
                ports.Add(value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // Discovery may be absent or replaced while the server is starting.
        }

        ports.Add(LauncherConfig.DefaultPort);
        return ports.Distinct();
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;
}
