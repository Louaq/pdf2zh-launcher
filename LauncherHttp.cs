using System.Net.Http;

namespace Pdf2zh.Launcher;

internal static class LauncherHttp
{
    internal static HttpClient Discovery { get; } = Create(LauncherConfig.DiscoveryTimeout, 16_384,
        useProxy: false, allowAutoRedirect: false);

    internal static HttpClient Metadata { get; } = Create(LauncherConfig.UpdateRequestTimeout, 1024 * 1024,
        useProxy: true, allowAutoRedirect: true);

    internal static HttpClient Api { get; } = Create(TimeSpan.FromSeconds(10), 1024 * 1024,
        useProxy: false, allowAutoRedirect: false);

    internal static HttpClient Download { get; } = Create(Timeout.InfiniteTimeSpan, 1024 * 1024,
        useProxy: true, allowAutoRedirect: true);

    private static HttpClient Create(TimeSpan timeout, long maxBufferBytes, bool useProxy, bool allowAutoRedirect)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = useProxy,
            AllowAutoRedirect = allowAutoRedirect,
        };
        var client = new HttpClient(handler)
        {
            Timeout = timeout,
            MaxResponseContentBufferSize = maxBufferBytes,
        };
        client.DefaultRequestHeaders.Add("User-Agent", LauncherConfig.UserAgent);
        return client;
    }
}
