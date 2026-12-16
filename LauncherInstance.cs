namespace Pdf2zh.Launcher;

internal sealed class LauncherInstance : IDisposable
{
    private const string MutexName = @"Local\Pdf2zh.Launcher.SingleInstance";
    private const string ActivationName = @"Local\Pdf2zh.Launcher.ShowWindow";

    private readonly Mutex mutex = new(false, MutexName);
    private readonly EventWaitHandle activation;
    private RegisteredWaitHandle? activationWait;
    private bool ownsMutex;
    private bool disposed;

    internal LauncherInstance()
    {
        try
        {
            activation = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationName);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    // Acquire and release on the application thread, which owns the mutex.
    internal bool TryAcquire()
    {
        try { ownsMutex = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { ownsMutex = true; }

        if (!ownsMutex)
            activation.Set();
        return ownsMutex;
    }

    internal void ListenForActivation(Action showWindow)
    {
        activationWait = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => showWindow(),
            null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        activationWait?.Unregister(null);
        activation.Dispose();
        if (ownsMutex)
            mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
