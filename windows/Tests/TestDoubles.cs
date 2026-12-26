using Livenook.Core.Abstractions;
using Livenook.Core.Protocol;

namespace Livenook.Tests;

internal sealed class FakeClock : IClock
{
    public FakeClock(DateTimeOffset? utcNow = null, TimeSpan? monotonicNow = null)
    {
        UtcNow = utcNow ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        MonotonicNow = monotonicNow ?? TimeSpan.FromSeconds(100);
    }

    public DateTimeOffset UtcNow { get; set; }

    public TimeSpan MonotonicNow { get; set; }

    public void AdvanceSeconds(double seconds)
    {
        var delta = TimeSpan.FromSeconds(seconds);
        UtcNow += delta;
        MonotonicNow += delta;
    }
}

internal sealed class FakePlayback : IPlayback
{
    public List<string> StartedPipes { get; } = [];
    public int StopCount { get; private set; }
    public bool? LastPaused { get; private set; }
    public (int Volume, bool Muted)? LastSound { get; private set; }
    public bool NextStartResult { get; set; } = true;
    public PlaybackStats? NextStats { get; set; }
    public TaskCompletionSource<PlaybackStats?>? DeferredStats { get; set; }

    public Task<bool> StartAsync(string pipeName, CancellationToken cancellationToken)
    {
        StartedPipes.Add(pipeName);
        return Task.FromResult(NextStartResult);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopCount++;
        return Task.CompletedTask;
    }

    public Task SetPausedAsync(bool paused, CancellationToken cancellationToken)
    {
        LastPaused = paused;
        return Task.CompletedTask;
    }

    public Task SetSoundAsync(int volume, bool muted, CancellationToken cancellationToken)
    {
        LastSound = (volume, muted);
        return Task.CompletedTask;
    }

    public Task<PlaybackStats?> GetStatsAsync(CancellationToken cancellationToken)
    {
        if (DeferredStats is not null)
        {
            return DeferredStats.Task;
        }

        return Task.FromResult(NextStats);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeRoomWorker : IRoomWorker
{
    private Action<BridgeEvent>? _onEvent;
    private Action? _onExited;

    public string? SiteCode { get; private set; }
    public string? SessionDirectory { get; private set; }
    public string? RoomAddress { get; private set; }
    public string? InitialAuthJson { get; private set; }
    public List<BridgeCommand> SentCommands { get; } = [];
    public Task? PendingCommand { get; set; }
    public int StopCount { get; private set; }

    public Task StartAsync(
        string siteCode,
        string sessionDirectory,
        string roomAddress,
        string? authJson,
        Action<BridgeEvent> onEvent,
        Action onExited,
        CancellationToken cancellationToken
    )
    {
        SiteCode = siteCode;
        SessionDirectory = sessionDirectory;
        RoomAddress = roomAddress;
        InitialAuthJson = authJson;
        _onEvent = onEvent;
        _onExited = onExited;
        return Task.CompletedTask;
    }

    public Task SendCommandAsync(BridgeCommand command, CancellationToken cancellationToken)
    {
        SentCommands.Add(command);
        return PendingCommand ?? Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopCount++;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public void Emit(string kind, params (string Key, string Value)[] fields)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = kind };
        foreach (var (k, v) in fields)
        {
            dict[k] = v;
        }

        _onEvent?.Invoke(new BridgeEvent(kind, dict));
    }

    public void TriggerExit() => _onExited?.Invoke();
}
