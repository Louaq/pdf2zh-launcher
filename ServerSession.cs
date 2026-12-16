using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Pdf2zh.Launcher;

internal sealed class ServerSession : IDisposable
{
    private readonly string directory;
    private readonly Action<Action> post;
    private readonly Action<Process, string?> onOutput;
    private readonly Action<ServerEndpoint> onEndpoint;
    private readonly Action onLost;
    private readonly Action<int> onExited;
    private readonly Action<string> log;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim stopGate = new(1, 1);
    private ManagedServerProcess? process;
    private FileStream? lease;
    private ServerEndpoint? endpoint;
    private int disposed;
    private bool stopped;

    internal ServerSession(string directory, Action<Action> post, Action<Process, string?> onOutput,
        Action<ServerEndpoint> onEndpoint, Action onLost, Action<int> onExited, Action<string> log)
    {
        this.directory = directory;
        this.post = post;
        this.onOutput = onOutput;
        this.onEndpoint = onEndpoint;
        this.onLost = onLost;
        this.onExited = onExited;
        this.log = log;
    }

    internal bool IsManaged => process is not null;
    internal ServerEndpoint? Endpoint => endpoint;

    internal async Task<bool> StartAsync(CancellationToken cancellation)
    {
        var discovered = await ServerDiscovery.DiscoverAsync(directory, cancellation).ConfigureAwait(false);
        if (discovered is not null)
        {
            cancellation.ThrowIfCancellationRequested();
            SetEndpoint(discovered.Value);
            _ = MonitorAsync(lifetime.Token);
            return true;
        }
        lease = ManagedServer.AcquireLock();
        try
        {
            process = ServerProcessLauncher.Start(directory, onOutput, log);
        }
        catch
        {
            lease.Dispose();
            lease = null;
            throw;
        }
        var managed = process!;
        _ = WatchWrapperAsync(managed, lifetime.Token);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (managed.HasExited)
                return false;
            var found = await ServerDiscovery.DiscoverAsync(directory, cancellation).ConfigureAwait(false);
            if (found is not null)
            {
                SetEndpoint(found.Value);
                _ = MonitorAsync(lifetime.Token);
                return true;
            }
            await Task.Delay(300, cancellation).ConfigureAwait(false);
        }
    }

    private async Task WatchWrapperAsync(ManagedServerProcess managed, CancellationToken token)
    {
        try
        {
            await managed.Wrapper.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (InvalidOperationException) { return; }
        var exitCode = managed.ExitCode;
        if (endpoint is null)
            return;
        ServerEndpoint? stillServing = null;
        try
        {
            stillServing = await ServerDiscovery.DiscoverAsync(directory, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) { }
        if (stillServing is not null)
        {
            endpoint = stillServing.Value;
            return;
        }
        post(() => onExited(exitCode));
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        var misses = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(LauncherConfig.HealthCheckIntervalSeconds), token).ConfigureAwait(false);
                ServerEndpoint? found;
                try { found = await ServerDiscovery.DiscoverAsync(directory, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (found is null)
                {
                    misses++;
                    if (misses >= 2)
                    {
                        if (process is not null && process.HasExited)
                        {
                            var exitCode = process.ExitCode;
                            endpoint = null;
                            post(() => onExited(exitCode));
                            break;
                        }
                        if (endpoint is not null)
                        {
                            endpoint = null;
                            post(onLost);
                        }
                        if (process is null)
                            break;
                    }
                    continue;
                }
                misses = 0;
                if (endpoint is null || !endpoint.Value.Equals(found.Value))
                    SetEndpoint(found.Value);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void SetEndpoint(ServerEndpoint value)
    {
        endpoint = value;
        post(() => onEndpoint(value));
    }

    internal async Task StopAsync(CancellationToken cancellation)
    {
        await stopGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (stopped)
                return;
            var current = endpoint;
            var managed = process;
            if (managed is null && current is not { IsBundled: true })
            {
                stopped = true;
                lifetime.Cancel();
                return;
            }
            if (current is { } known)
                await CancelActiveTasksAsync(known.Address).ConfigureAwait(false);

            using var listener = current is { IsBundled: true } bundled
                ? OpenListener(bundled.Address.Port)
                : null;
            if (listener is null && managed is null)
                throw new InvalidOperationException("无法确认内置 Server 的监听进程，请刷新连接后重试。");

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
            stopped = true;
            endpoint = null;
            lifetime.Cancel();
        }
        finally
        {
            stopGate.Release();
        }
    }

    private Process? OpenListener(int port)
    {
        try
        {
            return ServerListener.Open(port);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log("无法确认监听进程：" + ex.Message);
            return null;
        }
    }

    private async Task CancelActiveTasksAsync(Uri baseAddress)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        try
        {
            var ids = await ReadActiveTaskIdsAsync(baseAddress, token).ConfigureAwait(false);
            if (ids.Count == 0)
                return;
            log($"正在停止 Server：等待或取消 {ids.Count} 个进行中的任务…");
            foreach (var id in ids)
            {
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
                if ((await ReadActiveTaskIdsAsync(baseAddress, token).ConfigureAwait(false)).Count == 0)
                    return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or IOException or InvalidOperationException)
        {
            // Best effort: an older Server may not expose the task API.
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
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        var managed = Interlocked.Exchange(ref process, null);
        managed?.Dispose();
        var held = Interlocked.Exchange(ref lease, null);
        held?.Dispose();
    }
}
