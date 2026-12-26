using System.Text.RegularExpressions;

namespace Livenook.Core;

public sealed record PlatformInfo(int Index, string Name, string Code, string BaseUrl);

public enum RoomInputError
{
    None,
    InvalidSite,
    Empty,
    UnsupportedUrl,
    InvalidBiliRoomId,
    InvalidRoomId,
}

public sealed record RoomInputResolution(
    RoomLink? Link,
    int TargetSite,
    bool IsKuaishouHome,
    RoomInputError Error
)
{
    public bool IsValid => Error == RoomInputError.None && (Link is not null || IsKuaishouHome);
}

public sealed record RoomLink(int Site, string Address)
{
    public const string KuaishouHome = "https://live.kuaishou.com/";

    // Picker order and platform codes must stay aligned with Favorites.swift, room_links.py and docs/架构与协议.md.
    public static readonly IReadOnlyList<PlatformInfo> Platforms =
    [
        new(0, "抖音", "dy", "https://live.douyin.com/"),
        new(1, "虎牙", "hy", "https://www.huya.com/"),
        new(2, "斗鱼", "douyu", "https://www.douyu.com/"),
        new(3, "哔哩哔哩", "bili", "https://live.bilibili.com/"),
        new(4, "快手", "ks", "https://live.kuaishou.com/u/"),
    ];

    private static readonly Regex GenericIdRegex = new(@"^[a-zA-Z0-9_-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex BiliIdRegex = new(@"^[0-9]{1,19}$", RegexOptions.Compiled);

    private static readonly Regex KuaishouHomeRegex = new(
        @"^(?:https?://)?live\.kuaishou\.(?:com|cn)/?(?:\?.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex UrlExtractRegex = new(
        @"(?<![a-z0-9_.@/-])(?:https?://)?(live\.douyin\.com|v\.douyin\.com|(?:www\.|m\.)?huya\.com|(?:www\.|m\.)?douyu\.com|live\.bilibili\.com|b23\.tv|(?:live|v|www|c)\.kuaishou\.com|live\.kuaishou\.cn|m\.gifshow\.com|(?:livev|v)\.m\.chenzhongtech\.com)/(?:[a-z0-9_-]+/){0,3}[a-z0-9_-]+(?=/?(?:$|[\s?#，。！、；：…）】》」』)\]>]|[.,!;](?:\s|$)))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex QueryStopRegex = new(
        @"[\s#，。！、；：…）】》」』)\]>]",
        RegexOptions.Compiled
    );

    private static readonly Regex TrailingPunctuationRegex = new(
        @"[.,!;]+$",
        RegexOptions.Compiled
    );

    private static readonly HashSet<string> DouyuPrefixes = ["", "topic", "room", "room/share", "beta"];
    private static readonly HashSet<string> BiliPrefixes = ["", "blanc", "h5"];
    private static readonly HashSet<string> KuaishouPrefixes = ["u", "fw/live", "live", "profile"];

    public PlatformInfo PlatformInfo => Platforms[Site];

    public string Platform => Platforms[Site].Name;

    public string SiteCode => Platforms[Site].Code;

    public string Code
    {
        get
        {
            var segments = Address.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return segments.Length > 0 ? segments[^1] : string.Empty;
        }
    }

    public string Display
    {
        get
        {
            var baseUrl = Platforms[Site].BaseUrl;
            if (Address.StartsWith(baseUrl, StringComparison.Ordinal))
            {
                return Code;
            }

            return Address.StartsWith("https://", StringComparison.Ordinal)
                ? Address["https://".Length..]
                : Address;
        }
    }

    public static PlatformInfo? FindByCode(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        for (var i = 0; i < Platforms.Count; i++)
        {
            if (string.Equals(Platforms[i].Code, code, StringComparison.Ordinal))
            {
                return Platforms[i];
            }
        }

        return null;
    }

    public static RoomLink Direct(int site, string code)
    {
        if (site < 0 || site >= Platforms.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(site));
        }

        return new RoomLink(site, Platforms[site].BaseUrl + code);
    }

    public static bool ValidId(string? code, int site)
    {
        if (string.IsNullOrEmpty(code))
        {
            return false;
        }

        return site == 3 ? BiliIdRegex.IsMatch(code) : GenericIdRegex.IsMatch(code);
    }

    public static bool IsKuaishouHomeInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return KuaishouHomeRegex.IsMatch(raw.Trim());
    }

    public static int? DetectFullUrlSite(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var parsed = Parse(text);
        if (parsed is not null)
        {
            return parsed.Site;
        }

        return IsKuaishouHomeInput(text) ? 4 : null;
    }

    public static string GetErrorMessage(RoomInputError error) => error switch
    {
        RoomInputError.InvalidSite => "请先选择直播平台。",
        RoomInputError.Empty => "请输入直播间链接或房间号。",
        RoomInputError.UnsupportedUrl => "暂不支持该链接格式，请粘贴受支持平台的直播间网址或输入房间号。",
        RoomInputError.InvalidBiliRoomId => "哔哩哔哩房间号仅支持数字，或直接粘贴直播间网址。",
        RoomInputError.InvalidRoomId => "房间号格式有误（仅支持字母、数字、下划线和连字符）。",
        _ => string.Empty,
    };

    public static string GetEntryTooltip(int selectedSite) =>
        selectedSite == 4
            ? "输入快手 ID、直播间网址，或 live.kuaishou.com 选择当前推荐"
            : "粘贴任意支持平台的网址会自动切换平台，裸房间号按上方平台识别。";

    public static RoomLink? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var match = UrlExtractRegex.Match(raw);
        if (!match.Success)
        {
            return null;
        }

        var parts = match.Value.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count < 2)
        {
            return null;
        }

        if (parts[0].EndsWith(':'))
        {
            parts.RemoveAt(0);
        }

        if (parts.Count < 2)
        {
            return null;
        }

        var host = parts[0].ToLowerInvariant();
        var code = parts[^1];
        if (!ValidId(code, 0))
        {
            return null;
        }

        var prefix = parts.Count > 2
            ? string.Join('/', parts.Skip(1).Take(parts.Count - 2)).ToLowerInvariant()
            : string.Empty;

        switch (host)
        {
            case "v.douyin.com":
            case "b23.tv":
            case "v.kuaishou.com":
            {
                if (!string.IsNullOrEmpty(prefix))
                {
                    return null;
                }

                var site = host == "b23.tv" ? 3 : host == "v.kuaishou.com" ? 4 : 0;
                var suffix = site == 3 ? string.Empty : "/";
                return new RoomLink(site, $"https://{host}/{code}{suffix}");
            }
            case "live.douyin.com":
                return string.IsNullOrEmpty(prefix) ? Direct(0, code) : null;
            case "huya.com":
            case "www.huya.com":
            case "m.huya.com":
                return string.IsNullOrEmpty(prefix) ? Direct(1, code) : null;
            case "douyu.com":
            case "www.douyu.com":
            case "m.douyu.com":
            {
                if (prefix == "topic")
                {
                    var rid = ExtractQueryValue("rid", match.Index + match.Length, raw);
                    if (rid is not null)
                    {
                        return ValidId(rid, 2) ? Direct(2, rid) : null;
                    }
                }

                return DouyuPrefixes.Contains(prefix) ? Direct(2, code) : null;
            }
            case "live.bilibili.com":
                return BiliPrefixes.Contains(prefix) && ValidId(code, 3) ? Direct(3, code) : null;
            case "live.kuaishou.com":
            case "www.kuaishou.com":
            case "live.kuaishou.cn":
            case "c.kuaishou.com":
            case "m.gifshow.com":
            case "livev.m.chenzhongtech.com":
            case "v.m.chenzhongtech.com":
                return KuaishouPrefixes.Contains(prefix) ? Direct(4, code) : null;
            default:
                return null;
        }
    }

    public static RoomInputResolution ResolveInput(string? raw, int selectedSite)
    {
        var text = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return new RoomInputResolution(null, selectedSite, false, RoomInputError.Empty);
        }

        var parsed = Parse(text);
        if (parsed is not null)
        {
            return new RoomInputResolution(parsed, parsed.Site, false, RoomInputError.None);
        }

        if (IsKuaishouHomeInput(text))
        {
            return new RoomInputResolution(new RoomLink(4, KuaishouHome), 4, true, RoomInputError.None);
        }

        if (selectedSite < 0 || selectedSite >= Platforms.Count)
        {
            return new RoomInputResolution(null, selectedSite, false, RoomInputError.InvalidSite);
        }

        if (ValidId(text, selectedSite))
        {
            return new RoomInputResolution(Direct(selectedSite, text), selectedSite, false, RoomInputError.None);
        }

        if (text.Contains("://", StringComparison.Ordinal) || text.Contains('.') || text.Contains('/'))
        {
            return new RoomInputResolution(null, selectedSite, false, RoomInputError.UnsupportedUrl);
        }

        return new RoomInputResolution(
            null,
            selectedSite,
            false,
            selectedSite == 3 ? RoomInputError.InvalidBiliRoomId : RoomInputError.InvalidRoomId
        );
    }

    private static string? ExtractQueryValue(string name, int endIndex, string raw)
    {
        var cursor = endIndex;
        if (cursor < raw.Length && raw[cursor] == '/')
        {
            cursor++;
        }

        if (cursor >= raw.Length || raw[cursor] != '?')
        {
            return null;
        }

        var tail = raw[cursor..];
        var stopMatch = QueryStopRegex.Match(tail);
        var queryPart = stopMatch.Success ? tail[..stopMatch.Index] : tail;
        queryPart = TrailingPunctuationRegex.Replace(queryPart, string.Empty);
        if (queryPart.Length <= 1)
        {
            return null;
        }

        var pairs = queryPart[1..].Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var pair in pairs)
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            var value = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
            if (string.Equals(Uri.UnescapeDataString(key), name, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(value);
            }
        }

        return null;
    }
}
