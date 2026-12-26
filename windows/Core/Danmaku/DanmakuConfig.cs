using System.Text.Json.Serialization;

namespace Livenook.Core.Danmaku;

public enum DanmakuArea
{
    Quarter = 0,
    Half = 1,
    ThreeQuarters = 2,
    Full = 3,
}

public enum DanmakuSpeed
{
    Slow = 0,
    Normal = 1,
    Fast = 2,
}

public enum DanmakuDensity
{
    Low = 0,
    Medium = 1,
    High = 2,
}

public static class DanmakuEnumExtensions
{
    public static double ToRatio(this DanmakuArea area) => area switch
    {
        DanmakuArea.Quarter => 0.25,
        DanmakuArea.Half => 0.50,
        DanmakuArea.ThreeQuarters => 0.75,
        DanmakuArea.Full => 1.00,
        _ => 0.50,
    };

    public static string ToTitle(this DanmakuArea area) => area switch
    {
        DanmakuArea.Quarter => "1/4",
        DanmakuArea.Half => "半屏",
        DanmakuArea.ThreeQuarters => "3/4",
        DanmakuArea.Full => "全屏",
        _ => "半屏",
    };

    public static double ToDurationSeconds(this DanmakuSpeed speed) => speed switch
    {
        DanmakuSpeed.Slow => 11.0,
        DanmakuSpeed.Normal => 8.0,
        DanmakuSpeed.Fast => 5.5,
        _ => 8.0,
    };

    public static string ToTitle(this DanmakuSpeed speed) => speed switch
    {
        DanmakuSpeed.Slow => "慢",
        DanmakuSpeed.Normal => "适中",
        DanmakuSpeed.Fast => "快",
        _ => "适中",
    };

    public static double ToMinGap(this DanmakuDensity density) => density switch
    {
        DanmakuDensity.Low => 56.0,
        DanmakuDensity.Medium => 26.0,
        DanmakuDensity.High => 12.0,
        _ => 26.0,
    };

    public static int MaxActive(this DanmakuDensity density, int tracks) => density switch
    {
        DanmakuDensity.Low => Math.Max(5, tracks),
        DanmakuDensity.Medium => Math.Max(16, tracks * 2),
        DanmakuDensity.High => Math.Max(36, tracks * 4),
        _ => Math.Max(16, tracks * 2),
    };

    public static string ToTitle(this DanmakuDensity density) => density switch
    {
        DanmakuDensity.Low => "精简",
        DanmakuDensity.Medium => "适中",
        DanmakuDensity.High => "密集",
        _ => "适中",
    };
}

public sealed record DanmakuConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = true;

    [JsonPropertyName("opacity")]
    public double Opacity { get; init; } = 0.85;

    [JsonPropertyName("area")]
    public DanmakuArea Area { get; init; } = DanmakuArea.Half;

    [JsonPropertyName("fontSize")]
    public double FontSize { get; init; } = 20.0;

    [JsonPropertyName("speed")]
    public DanmakuSpeed Speed { get; init; } = DanmakuSpeed.Normal;

    [JsonPropertyName("density")]
    public DanmakuDensity Density { get; init; } = DanmakuDensity.Medium;

    [JsonPropertyName("dedupSpam")]
    public bool DedupSpam { get; init; } = true;

    [JsonPropertyName("blockedKeywords")]
    public IReadOnlyList<string> BlockedKeywords { get; init; } = Array.Empty<string>();

    public static DanmakuConfig Defaults { get; } = new();

    public DanmakuConfig Clamped()
    {
        var opacity = double.IsFinite(Opacity) ? Math.Clamp(Opacity, 0.20, 1.0) : 0.85;
        var fontSize = double.IsFinite(FontSize) ? Math.Clamp(Math.Round(FontSize), 14.0, 32.0) : 20.0;
        var area = Enum.IsDefined(Area) ? Area : DanmakuArea.Half;
        var speed = Enum.IsDefined(Speed) ? Speed : DanmakuSpeed.Normal;
        var density = Enum.IsDefined(Density) ? Density : DanmakuDensity.Medium;

        var cleaned = (BlockedKeywords ?? [])
            .Select(word => word?.Trim() ?? string.Empty)
            .Where(word => word.Length > 0)
            .Select(word => word.Length <= 40 ? word : word[..40])
            .DistinctBy(word => word.ToLowerInvariant(), StringComparer.Ordinal)
            .Take(100)
            .ToList();

        return this with
        {
            Opacity = opacity,
            FontSize = fontSize,
            Area = area,
            Speed = speed,
            Density = density,
            BlockedKeywords = cleaned,
        };
    }

    public bool ValueEquals(DanmakuConfig? other)
    {
        if (other is null)
        {
            return false;
        }

        return Enabled == other.Enabled
            && Math.Abs(Opacity - other.Opacity) < 0.0001
            && Area == other.Area
            && Math.Abs(FontSize - other.FontSize) < 0.0001
            && Speed == other.Speed
            && Density == other.Density
            && DedupSpam == other.DedupSpam
            && BlockedKeywords.SequenceEqual(other.BlockedKeywords, StringComparer.Ordinal);
    }
}

public sealed class DanmakuConfigStore
{
    public const string FileName = "弹幕设置.json";

    public string FilePath { get; }

    public DanmakuConfig Config { get; private set; }

    public DanmakuConfigStore(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? GetDefaultPath() : filePath;
        Config = LocalJsonFile.ReadSettings<DanmakuConfig>(FilePath)?.Clamped() ?? DanmakuConfig.Defaults;
    }

    public static string GetDefaultPath() => LocalJsonFile.DefaultPath(FileName);

    public bool Update(DanmakuConfig next)
    {
        var clamped = next.Clamped();
        if (clamped.ValueEquals(Config))
        {
            return false;
        }

        Config = clamped;
        LocalJsonFile.SaveSettings(FilePath, clamped);
        return true;
    }
}
