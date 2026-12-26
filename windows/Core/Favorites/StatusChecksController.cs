using Livenook.Core.Abstractions;
using Livenook.Core.Protocol;

namespace Livenook.Core.Favorites;

public interface IStatusCheckerWorker : IAsyncDisposable
{
    Task RunAsync(
        IReadOnlyList<string> addresses,
        Action<StatusResult> onResult,
        Action onCompleted,
        CancellationToken cancellationToken
    );

    Task StopAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Batch broadcast status controller matching LiveList.swift:
/// - 60 s cache window (bypassed when force = true or room set changed).
/// - Tracks incremental progress during a batch without reordering rows mid-flight.
/// - Reorders live rooms to the top once after completion; marks missing responses as Unknown.
/// </summary>
public sealed class StatusChecksController : IAsyncDisposable
{
    public const double CacheTtlSeconds = 60.0;

    private readonly Func<IStatusCheckerWorker?> _workerFactory;
    private readonly IClock _clock;
    private readonly Action<Action> _dispatchToUi;

    private readonly Dictionary<string, BroadcastStatus> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _authors = new(StringComparer.Ordinal);
    private IStatusCheckerWorker? _activeWorker;
    private long _generation;
    private bool _disposed;

    public StatusChecksController(
        Func<IStatusCheckerWorker?> workerFactory,
        IClock clock,
        Action<Action>? dispatchToUi = null
    )
    {
        _workerFactory = workerFactory;
        _clock = clock;
        _dispatchToUi = dispatchToUi ?? (action => action());
    }

    public event Action? Changed;

    public IReadOnlyDictionary<string, BroadcastStatus> States => _states;

    public DateTimeOffset? LastCheckedUtc { get; private set; }

    public bool IsBusy { get; private set; }

    public int Progress { get; private set; }

    public int Total => _states.Count;

    public static string GetStatusTitle(BroadcastStatus status) => status switch
    {
        BroadcastStatus.Live => "直播中",
        BroadcastStatus.Offline => "未开播",
        BroadcastStatus.Replay => "轮播中",
        BroadcastStatus.Checking => "查询中",
        _ => "未知",
    };

    public BroadcastStatus GetStatus(string address) =>
        _states.TryGetValue(address, out var status) ? status : BroadcastStatus.Checking;

    public string GetAuthor(string address) => _authors.GetValueOrDefault(address, string.Empty);

    public IReadOnlyList<SavedRoom> SortRooms(IReadOnlyList<SavedRoom> rooms)
    {
        var live = new List<SavedRoom>();
        var others = new List<SavedRoom>();
        foreach (var room in rooms)
        {
            if (_states.TryGetValue(room.Address, out var status) && status == BroadcastStatus.Live)
            {
                live.Add(room);
            }
            else
            {
                others.Add(room);
            }
        }

        live.AddRange(others);
        return live;
    }

    public async Task<bool> RefreshAsync(
        IReadOnlyList<SavedRoom> rooms,
        bool force = false,
        CancellationToken cancellationToken = default
    )
    {
        if (_disposed)
        {
            return false;
        }

        var addresses = rooms
            .Select(r => RoomLink.Parse(r.Address)?.Address)
            .Where(a => !string.IsNullOrEmpty(a))
            .Select(a => a!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var sameSet = addresses.Count == _states.Count && addresses.All(_states.ContainsKey);
        if (addresses.Count > 0 && sameSet)
        {
            var cached = LastCheckedUtc is { } last && (_clock.UtcNow - last).TotalSeconds < CacheTtlSeconds;
            if (IsBusy || (!force && cached))
            {
                return false;
            }
        }

        var gen = Interlocked.Increment(ref _generation);
        await StopWorkerAsync(cancellationToken);
        if (!IsCurrent(gen))
        {
            return false;
        }

        Progress = 0;
        if (addresses.Count == 0)
        {
            _states.Clear();
            _authors.Clear();
            LastCheckedUtc = null;
            NotifyChanged();
            return false;
        }

        var initial = addresses.Select(GetStatus).ToArray();
        _states.Clear();
        for (var i = 0; i < addresses.Count; i++)
        {
            _states[addresses[i]] = initial[i];
        }

        var pending = addresses.ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _authors.Keys.Where(address => !pending.Contains(address)).ToArray())
        {
            _authors.Remove(removed);
        }

        var worker = _workerFactory();
        if (worker is null)
        {
            FinishBatch(gen, pending);
            return false;
        }

        _activeWorker = worker;
        IsBusy = true;
        NotifyChanged();

        try
        {
            await worker.RunAsync(
                addresses,
                result => Dispatch(() =>
                {
                    if (!IsCurrent(gen) || !_states.ContainsKey(result.Address))
                    {
                        return;
                    }

                    pending.Remove(result.Address);
                    Progress = Total - pending.Count;
                    _states[result.Address] = result.Status;
                    if (!string.IsNullOrWhiteSpace(result.AuthorName))
                    {
                        _authors[result.Address] = result.AuthorName;
                    }
                    NotifyChanged();
                }),
                () => Dispatch(() => FinishBatch(gen, pending)),
                cancellationToken
            ).ConfigureAwait(false);
            return true;
        }
        catch
        {
            Dispatch(() => FinishBatch(gen, pending));
            return false;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _generation);
        return StopWorkerAsync(cancellationToken);
    }

    private Task StopWorkerAsync(CancellationToken cancellationToken)
    {
        var worker = Interlocked.Exchange(ref _activeWorker, null);
        IsBusy = false;
        return worker is null
            ? Task.CompletedTask
            : WorkerCleanup.StopAndDisposeAsync(worker, worker.StopAsync, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        return new ValueTask(StopAsync(CancellationToken.None));
    }

    private bool IsCurrent(long generation) => !_disposed && Volatile.Read(ref _generation) == generation;

    private void FinishBatch(long generation, HashSet<string> pending)
    {
        if (!IsCurrent(generation))
        {
            return;
        }

        // Invalidate queued results and duplicate completion callbacks for this batch.
        Interlocked.Increment(ref _generation);
        var worker = Interlocked.Exchange(ref _activeWorker, null);
        IsBusy = false;
        LastCheckedUtc = _clock.UtcNow;

        foreach (var address in pending)
        {
            _states[address] = BroadcastStatus.Unknown;
        }

        NotifyChanged();

        if (worker is not null)
        {
            _ = WorkerCleanup.DisposeQuietlyAsync(worker);
        }
    }

    private void Dispatch(Action action)
    {
        if (!_disposed)
        {
            _dispatchToUi(action);
        }
    }

    private void NotifyChanged() => Changed?.Invoke();
}
