using Livenook.Core.Protocol;

namespace Livenook.Core.Abstractions;

public interface IClock
{
    DateTimeOffset UtcNow { get; }

    TimeSpan MonotonicNow { get; }
}

public readonly record struct PlaybackStats(
    uint Width,
    uint Height,
    bool HasError,
    long TimeMs,
    long ReceivedBytes = 0,
    int BufferedBytes = 0,
    bool PipeClosed = false,
    bool Ended = false
);

public interface IPlayback : IAsyncDisposable
{
    Task<bool> StartAsync(string pipeName, CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);

    Task SetPausedAsync(bool paused, CancellationToken cancellationToken);

    Task SetSoundAsync(int volume, bool muted, CancellationToken cancellationToken);

    Task<PlaybackStats?> GetStatsAsync(CancellationToken cancellationToken);
}

public interface IRoomWorker : IAsyncDisposable
{
    Task StartAsync(
        string siteCode,
        string sessionDirectory,
        string roomAddress,
        string? authJson,
        Action<BridgeEvent> onEvent,
        Action onExited,
        CancellationToken cancellationToken
    );

    Task SendCommandAsync(BridgeCommand command, CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);
}

public interface IAccountStore
{
    string? Load(string siteCode);

    bool Save(string siteCode, string payloadJson);

    bool Clear(string siteCode);

    bool IsLoggedIn(string siteCode);

    string GetAccountName(string siteCode);
}

internal static class WorkerCleanup
{
    // A failed stop (including cancellation) must not prevent the final resource release.
    public static async Task StopAndDisposeAsync(
        IAsyncDisposable worker,
        Func<CancellationToken, Task> stop,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            await stop(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Dispose is still required if the subprocess has already exited.
        }

        await DisposeQuietlyAsync(worker).ConfigureAwait(false);
    }

    public static async Task DisposeQuietlyAsync(IAsyncDisposable worker)
    {
        try
        {
            await worker.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Cleanup is best effort. Do not interrupt the next session or directory cleanup.
        }
    }
}
