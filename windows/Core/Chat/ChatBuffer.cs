using System.Text;

namespace Livenook.Core.Chat;

public sealed record ChatEntry(long Id, string Sender, string Text, int ColorIndex);

public sealed record ChatFlushResult(
    IReadOnlyList<ChatEntry> Added,
    int TrimmedFromFront,
    bool ShouldScrollToBottom,
    int UnreadCount,
    bool ShowUnreadPill,
    IReadOnlyList<string> DanmakuTexts
);

/// <summary>
/// Pure C# live-chat batching, retention capping, and scroll-anchor state manager.
/// Mirrors Chat.swift invariants:
/// - 50 ms batch flush window (driven by UI timer).
/// - 500 retained messages when pinned to bottom; 1500 reading buffer cap when scrolled up.
/// - Preserves reading anchor and unread count while scrolled up or selecting text; trims back to 500 upon return.
/// </summary>
public sealed class ChatBuffer
{
    public const int RetainedLimit = 500;
    public const int ReadingBufferLimit = 1500;
    public const int BatchFlushIntervalMs = 50;
    public const int MaxSenderLength = 64;
    public const int MaxTextLength = 700;
    public const int ColorPaletteSize = 7;

    private readonly Queue<(string Name, string Text)> _pending = new();
    private readonly List<ChatEntry> _entries = [];
    private long _nextId;

    public IReadOnlyList<ChatEntry> Entries => _entries;

    public bool FollowsBottom { get; private set; } = true;

    public int UnreadCount { get; private set; }

    public bool ShowUnreadPill => !FollowsBottom && UnreadCount > 0;

    public long TotalMessageCount { get; private set; }

    public bool HasPending => _pending.Count > 0;

    public bool Enqueue(string? name, string? text)
    {
        var wasEmpty = _pending.Count == 0;
        if (_pending.Count >= ReadingBufferLimit)
        {
            _pending.Dequeue();
        }
        _pending.Enqueue((name ?? string.Empty, text ?? string.Empty));
        return wasEmpty;
    }

    public ChatFlushResult Flush(bool isPinnedAtBottom, bool hasTextSelection)
    {
        if (_pending.Count == 0)
        {
            return new ChatFlushResult([], 0, false, UnreadCount, ShowUnreadPill, []);
        }

        var added = new List<ChatEntry>(_pending.Count);
        var danmakuTexts = new List<string>(_pending.Count);

        foreach (var (rawName, rawText) in _pending)
        {
            var sender = Clip(rawName, MaxSenderLength).Trim();
            var message = Clip(rawText, MaxTextLength).Trim();
            if (string.IsNullOrEmpty(message))
            {
                continue;
            }

            var displayName = string.IsNullOrEmpty(sender) ? "观众" : sender;
            var colorIndex = ComputeColorIndex(sender);
            var entry = new ChatEntry(++_nextId, displayName, message, colorIndex);
            added.Add(entry);
            danmakuTexts.Add(message);
        }

        _pending.Clear();
        if (added.Count == 0)
        {
            return new ChatFlushResult([], 0, false, UnreadCount, ShowUnreadPill, []);
        }

        var pinned =
            TotalMessageCount == 0
            || ((FollowsBottom || isPinnedAtBottom) && !hasTextSelection);

        var activeLimit = pinned ? RetainedLimit : ReadingBufferLimit;
        _entries.AddRange(added);
        TotalMessageCount += added.Count;

        var trimmed = TrimFrontTo(activeLimit);

        FollowsBottom = pinned;
        UnreadCount = pinned ? 0 : UnreadCount + added.Count;

        return new ChatFlushResult(
            added,
            trimmed,
            pinned,
            UnreadCount,
            ShowUnreadPill,
            danmakuTexts
        );
    }

    public int OnUserScrolled(bool isPinnedAtBottom, bool viewportSizeChanged, bool sidebarHidden)
    {
        // A collapsed or reflowing viewport can report either end of the scroll range.
        // Neither is evidence that the reader changed their intent.
        if (viewportSizeChanged || sidebarHidden)
        {
            return 0;
        }

        if (isPinnedAtBottom)
        {
            return JumpToLatest();
        }

        FollowsBottom = false;
        return 0;
    }

    public int JumpToLatest()
    {
        FollowsBottom = true;
        UnreadCount = 0;
        return TrimFrontTo(RetainedLimit);
    }

    public void Clear()
    {
        _pending.Clear();
        _entries.Clear();
        FollowsBottom = true;
        UnreadCount = 0;
        TotalMessageCount = 0;
    }

    private int TrimFrontTo(int limit)
    {
        var overflow = _entries.Count - limit;
        if (overflow <= 0)
        {
            return 0;
        }

        _entries.RemoveRange(0, overflow);
        return overflow;
    }

    private static string Clip(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private static int ComputeColorIndex(string sender)
    {
        var hash = 0;
        foreach (var b in Encoding.UTF8.GetBytes(sender))
        {
            hash = (hash * 31 + b) % ColorPaletteSize;
        }

        return hash;
    }
}
