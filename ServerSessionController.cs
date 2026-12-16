namespace Pdf2zh.Launcher;

internal sealed class ServerSessionController(Action<Action> post, Action<string> log) : IDisposable
{
    internal ServerSession? Current { get; private set; }
    internal ServerEndpoint? Endpoint { get; private set; }

    internal ServerSession Create(Action<string?> onOutput, Action<ServerEndpoint> onEndpoint,
        Action onLost, Action<int> onExited)
    {
        var session = new ServerSession(ManagedServer.DirectoryPath,
            (source, line) => Dispatch(source, () => onOutput(line)),
            (source, endpoint) => Dispatch(source, () =>
            {
                Endpoint = endpoint;
                onEndpoint(endpoint);
            }),
            source => Dispatch(source, () =>
            {
                Endpoint = null;
                onLost();
            }),
            (source, exitCode) => Dispatch(source, () => onExited(exitCode)), log);
        Current = session;
        return session;
    }

    internal async Task<ServerEndpoint?> StartAsync(ServerSession session)
    {
        var endpoint = await session.StartAsync();
        if (ReferenceEquals(Current, session) && !session.StartupCancelled)
            Endpoint = endpoint;
        return endpoint;
    }

    private void Dispatch(ServerSession source, Action action) => post(() =>
    {
        if (ReferenceEquals(Current, source))
            action();
    });

    internal void Release(ServerSession session)
    {
        if (ReferenceEquals(Current, session))
        {
            Current = null;
            Endpoint = null;
        }
        session.Dispose();
    }

    public void Dispose()
    {
        if (Current is { } session)
            Release(session);
    }
}
