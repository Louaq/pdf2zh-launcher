using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Pdf2zh.Launcher;

internal sealed class ServerSession : IDisposable
{
    private readonly string directory;
    private readonly Action<ServerSession, string?> onOutput;
    private readonly Action<ServerSession, ServerEndpoint> onEndpoint;
    private readonly Action<ServerSession> onLost;
    private readonly Action<ServerSession, int> onExited;
    private readonly Action<string> log;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationTokenSource startup = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private ManagedServerProcess? process;
    private FileStream? lease;
    private ServerDiscovery.Connection? connection;
    private int disposed;
    private bool? stoppedServer;

    internal ServerSession(string directory, Action<ServerSession, string?> onOutput,
        Action<ServerSession, ServerEndpoint> onEndpoint, Action<ServerSession> onLost,
        Action<ServerSession, int> onExited, Action<string> log)
    {
        this.directory = directory;
        this.onOutput = onOutput;
        this.onEndpoint = onEndpoint;
        this.onLost = onLost;
        this.onExited = onExited;
        this.log = log;
    }

    internal bool IsManaged => process is not null;
    internal int ExitCode => process?.ExitCode ?? -1;
    internal bool StartupCancelled => startup.IsCancellationRequested;

    internal async Task<ServerEndpoint?> StartAsync()
    {
        var token = startup.Token;
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var found = await ServerDiscovery.ConnectAsync(directory, null, token).ConfigureAwait(false);
            if (found is null)
            {
                token.ThrowIfCancellationRequested();
                lease = ManagedServer.AcquireLock();
                var managed = ServerProcessLauncher.Start(directory, line => onOutput(this, line), log);
                process = managed;
                while (true)
                {
                    found = await ServerDiscovery.ConnectAsync(directory, managed, token).ConfigureAwait(false);
                    if (found is not null)
                        break;
                    if (managed.HasExited)
                    {
                        await managed.Wrapper.WaitForExitAsync(token).ConfigureAwait(false);
                        if (managed.ExitCode != 0)
                            return null;

                        // A successful wrapper exit can mean that Python reused an existing server.
                        found = await ServerDiscovery.ConnectAsync(directory, null, token).ConfigureAwait(false);
                        if (found is null)
                            return null;
                        ReleaseProcess();
                        break;
                    }
                    await Task.Delay(300, token).ConfigureAwait(false);
                }
            }

            token.ThrowIfCancellationRequested();
            connection = found.Value;
            _ = MonitorAsync(found.Value, process, lifetime.Token);
            return found.Value.Endpoint;
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private async Task MonitorAsync(ServerDiscovery.Connection connected, ManagedServerProcess? managed,
        CancellationToken token)
    {
        var misses = 0;
        var endpoint = connected.Endpoint;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(LauncherConfig.HealthCheckIntervalSeconds), token).ConfigureAwait(false);
                var found = await ServerDiscovery.RefreshAsync(connected, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (found is null)
                {
                    if (managed is not null && managed.HasExited)
                    {
                        onExited(this, managed.ExitCode);
                        return;
                    }
                    misses++;
                    if (misses < 2)
                        continue;
                    if (misses == 2)
                        onLost(this);
                    if (managed is null)
                        return;
                    continue;
                }
                if (misses >= 2 || endpoint != found.Value)
                    onEndpoint(this, found.Value);
                endpoint = found.Value;
                misses = 0;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    internal async Task<bool> StopAsync()
    {
        startup.Cancel();
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stoppedServer is { } stopped)
                return stopped;

            var managed = process;
            var current = connection;
            using var listener = current is { } connected && (managed is not null || connected.Endpoint.IsBundled)
                ? ServerListener.Open(connected.Endpoint.Address.Port, connected.Listener, requireDiscoveryRecord: managed is null)
                : null;
            if (listener is not null && current is { } known)
                await CancelActiveTasksAsync(known).ConfigureAwait(false);

            if (listener is { HasExited: false })
                listener.Kill(entireProcessTree: true);
            if (managed is not null && !managed.HasExited)
                managed.Wrapper.Kill(entireProcessTree: true);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                if (listener is not null && !listener.HasExited)
                    await listener.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                if (managed is not null && !managed.HasExited)
                    await managed.Wrapper.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("等待 Server 进程退出超时。");
            }

            var stoppedProcess = listener is not null || managed is not null;
            stoppedServer = stoppedProcess;
            lifetime.Cancel();
            return stoppedProcess;
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private async Task CancelActiveTasksAsync(ServerDiscovery.Connection connected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        try
        {
            var baseAddress = connected.Endpoint.Address;
            if (ServerListener.Identify(baseAddress.Port) != connected.Listener)
                return;
            var ids = await ReadActiveTaskIdsAsync(baseAddress, token).ConfigureAwait(false);
            if (ids.Count == 0)
                return;
            onOutput(this, $"正在停止 Server：等待或取消 {ids.Count} 个进行中的任务…");
            foreach (var id in ids)
            {
                if (ServerListener.Identify(baseAddress.Port) != connected.Listener)
                    return;
                using var content = new StringContent(
                    JsonSerializer.Serialize(new Dictionary<string, string> { ["taskId"] = id }),
                    Encoding.UTF8, "application/json");
                using var response = await LauncherHttp.Api.PostAsync(
                    new Uri(baseAddress, "api/task/cancel"), content, token).ConfigureAwait(false);
            }
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(300, token).ConfigureAwait(false);
                if (ServerListener.Identify(baseAddress.Port) != connected.Listener)
                    return;
                if ((await ReadActiveTaskIdsAsync(baseAddress, token).ConfigureAwait(false)).Count == 0)
                    return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or IOException or InvalidOperationException)
        {
            onOutput(this, "无法确认 Server 任务已取消：" + ex.Message);
        }
    }

    private static async Task<List<string>> ReadActiveTaskIdsAsync(Uri baseAddress, CancellationToken token)
    {
        var ids = new List<string>();
        using var response = await LauncherHttp.Api.GetAsync(new Uri(baseAddress, "api/tasks"), token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return ids;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
            return ids;
        foreach (var task in tasks.EnumerateArray())
        {
            if (task.ValueKind == JsonValueKind.Object &&
                task.TryGetProperty("taskId", out var id) && id.ValueKind == JsonValueKind.String &&
                id.GetString() is { Length: > 0 } text)
                ids.Add(text);
        }
        return ids;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        lifetime.Cancel();
        startup.Cancel();
        ReleaseProcess();
    }

    private void ReleaseProcess()
    {
        var managed = Interlocked.Exchange(ref process, null);
        var held = Interlocked.Exchange(ref lease, null);
        try { managed?.Dispose(); }
        finally { held?.Dispose(); }
    }
}
