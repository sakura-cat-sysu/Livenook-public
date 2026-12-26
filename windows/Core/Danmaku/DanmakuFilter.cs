namespace Livenook.Core.Danmaku;

public sealed class DanmakuFilter
{
    public const double SpamWindowSeconds = 3.0;

    private List<string> _lowerKeywords = [];
    private Dictionary<string, double> _recent = new(StringComparer.Ordinal);
    private bool _dedupEnabled = true;
    private double _lastPrune;

    public void Configure(bool dedup, IReadOnlyList<string> keywords)
    {
        _dedupEnabled = dedup;
        _lowerKeywords = keywords
            .Select(k => (k ?? string.Empty).Trim().ToLowerInvariant())
            .Where(k => !string.IsNullOrEmpty(k))
            .ToList();
        if (!dedup)
        {
            _recent.Clear();
        }
    }

    public void Reset()
    {
        _recent.Clear();
        _lastPrune = 0;
    }

    public bool Accepts(string? rawText, double nowSeconds)
    {
        var text = (rawText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var lowered = text.ToLowerInvariant();
        foreach (var word in _lowerKeywords)
        {
            if (lowered.Contains(word, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (!_dedupEnabled)
        {
            return true;
        }

        if (nowSeconds - _lastPrune > 5.0 || _recent.Count > 256)
        {
            var kept = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var kv in _recent)
            {
                if (nowSeconds - kv.Value < SpamWindowSeconds)
                {
                    kept[kv.Key] = kv.Value;
                }
            }

            _recent = kept;
            _lastPrune = nowSeconds;
        }

        if (_recent.TryGetValue(lowered, out var prev) && nowSeconds - prev < SpamWindowSeconds)
        {
            return false;
        }

        _recent[lowered] = nowSeconds;
        return true;
    }
}

public sealed class DanmakuQueue
{
    public const int Capacity = 36;
    public const double MaxWaitSeconds = 1.5;

    private readonly Queue<(string Text, double Arrival)> _items = new(Capacity);
    private double _lastLaunch = double.NegativeInfinity;

    public int Count => _items.Count;

    public bool IsEmpty => _items.Count == 0;

    public void Clear()
    {
        _items.Clear();
        _lastLaunch = double.NegativeInfinity;
    }

    public void Append(IReadOnlyList<string> texts, double nowSeconds)
    {
        var start = Math.Max(0, texts.Count - Capacity);
        for (var i = start; i < texts.Count; i++)
        {
            if (_items.Count == Capacity)
            {
                _items.Dequeue();
            }

            _items.Enqueue((texts[i], nowSeconds));
        }
    }

    public string? PopReady(double nowSeconds)
    {
        while (_items.TryPeek(out var item) && nowSeconds - item.Arrival > MaxWaitSeconds)
        {
            _items.Dequeue();
        }

        if (!_items.TryPeek(out var first))
        {
            return null;
        }

        var deadline = first.Arrival + MaxWaitSeconds - 0.1;
        var gap = Math.Min(0.30, Math.Max(1.0 / 60.0, (deadline - _lastLaunch) / _items.Count));
        if (nowSeconds < _lastLaunch + gap)
        {
            return null;
        }

        _lastLaunch = nowSeconds;
        return _items.Dequeue().Text;
    }
}
