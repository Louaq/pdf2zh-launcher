using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Pdf2zh.Launcher;

internal static class ServerDiscovery
{
    private static readonly HttpClient Http = LauncherHttp.Discovery;

    internal static async Task<ServerEndpoint?> DiscoverAsync(string directory, CancellationToken cancellation)
    {
        var ports = CandidatePorts(directory);
        var probes = ports.Select(port => ProbeAsync(port, cancellation)).ToArray();
        var results = await Task.WhenAll(probes).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        foreach (var result in results)
        {
            if (result is not null)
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
            if (int.TryParse(File.ReadAllText(Path.Combine(directory, "launcher-port.txt")), out var port) &&
                port is >= 1 and <= 65535)
                return new[] { port };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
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
