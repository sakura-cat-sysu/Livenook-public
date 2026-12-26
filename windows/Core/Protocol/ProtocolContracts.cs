using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Livenook.Core.Protocol;

public static class ProtocolContracts
{
    public const int MaxCommandLineLength = 16384;

    public static readonly IReadOnlyList<string> PlaybackCommands =
    [
        "auth",
        "chat",
        "chooseKS",
        "quality",
        "refresh",
        "seek",
    ];

    public static readonly IReadOnlyList<string> PlaybackEvents =
    [
        "auth",
        "chatError",
        "chatStatus",
        "chooseKS",
        "error",
        "info",
        "invalid",
        "media",
        "msg",
        "quality",
        "raw",
        "room",
        "status",
        "time",
    ];

    public static readonly IReadOnlyList<string> AuthCommands =
    [
        "cancel",
        "refresh",
    ];

    public static readonly IReadOnlySet<string> SupportedAuthSites = new HashSet<string>(StringComparer.Ordinal)
    {
        "bili",
        "douyu",
    };

    public static readonly IReadOnlyList<string> AuthEvents =
    [
        "done",
        "error",
        "qr",
        "status",
    ];

    public static readonly IReadOnlyList<string> WireBroadcastStates =
    [
        "live",
        "offline",
        "replay",
        "unknown",
    ];

    public static readonly HashSet<string> ValidTimelineStates =
    [
        "wait",
        "play",
        "end",
        "closed",
    ];

    public static readonly Regex PipeNameRegex = new(@"^[0-9a-f]{24}$", RegexOptions.Compiled);
}

public sealed record BridgeCommand(string Op, string Value = "")
{
    public static BridgeCommand Refresh() => new("refresh", string.Empty);

    public static BridgeCommand RecoverMedia(string pipe) => new("refresh", "media:" + pipe);

    public static BridgeCommand Quality(string tierKey) => new("quality", tierKey);

    public static BridgeCommand Seek(long targetMs) => new("seek", targetMs.ToString());

    public static BridgeCommand SeekToLive() => new("seek", "-1");

    public static BridgeCommand Chat() => new("chat", string.Empty);

    public static BridgeCommand ChooseKuaishou(string anchorId) => new("chooseKS", anchorId);

    public static BridgeCommand AuthLogout() => new("auth", string.Empty);

    public static BridgeCommand AuthLogin(string payloadJson, string wantedKey = "")
    {
        if (string.IsNullOrEmpty(payloadJson))
        {
            return AuthLogout();
        }

        var wrapped = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["payload"] = payloadJson,
            ["wanted"] = wantedKey,
        });
        return new BridgeCommand("auth", wrapped);
    }

    public string ToJsonLine()
    {
        var line = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["op"] = Op,
            ["value"] = Value ?? string.Empty,
        });
        if (line.Length > ProtocolContracts.MaxCommandLineLength)
        {
            throw new InvalidOperationException(
                $"Command line exceeds {ProtocolContracts.MaxCommandLineLength} characters."
            );
        }

        return line;
    }

    public byte[] ToUtf8LineBytes() => Encoding.UTF8.GetBytes(ToJsonLine() + "\n");
}

public sealed record AuthCommand(string Op)
{
    public static AuthCommand Refresh() => new("refresh");

    public static AuthCommand Cancel() => new("cancel");

    public string ToJsonLine() => JsonSerializer.Serialize(new Dictionary<string, string> { ["op"] = Op });

    public byte[] ToUtf8LineBytes() => Encoding.UTF8.GetBytes(ToJsonLine() + "\n");
}

public sealed record KuaishouCandidate(string AnchorId, string Name, string Title);

public sealed record QualityOption(string Key, string Label);

public sealed record QualityStateEvent(
    string Selected,
    IReadOnlyList<QualityOption> Options,
    IReadOnlyList<string> Locked,
    bool LoggedIn,
    bool Busy
);

public sealed record MediaEvent(string Name, long OffsetMs, bool IsArchive);

public sealed record TimelineEvent(long FirstMs, long LastMs, long CurrentMs, string State, bool Ended);

public sealed record BridgeEvent(string Kind, IReadOnlyDictionary<string, string> Fields)
{
    public string Get(string key) => Fields.TryGetValue(key, out var value) ? value : string.Empty;

    public bool TryParseKuaishouChoices(out IReadOnlyList<KuaishouCandidate> candidates)
    {
        candidates = Array.Empty<KuaishouCandidate>();
        if (Kind != "chooseKS")
        {
            return false;
        }

        try
        {
            var raw = JsonSerializer.Deserialize<List<List<string>>>(Get("options"));
            if (raw is null || raw.Count == 0)
            {
                return false;
            }

            var list = new List<KuaishouCandidate>(raw.Count);
            foreach (var row in raw)
            {
                if (row is not [string id, string name, string title] || !RoomLink.ValidId(id, 4))
                {
                    return false;
                }

                list.Add(new KuaishouCandidate(id, name, title));
            }

            candidates = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public bool TryParseQuality(out QualityStateEvent? result)
    {
        result = null;
        if (Kind != "quality")
        {
            return false;
        }

        try
        {
            var rawOptions = JsonSerializer.Deserialize<List<List<string>>>(Get("options"));
            if (rawOptions is null)
            {
                return false;
            }

            var options = new List<QualityOption>(rawOptions.Count);
            foreach (var pair in rawOptions)
            {
                if (pair is [string key, string label])
                {
                    options.Add(new QualityOption(key, label));
                }
            }

            var rawLocked = Get("locked");
            List<string> locked = string.IsNullOrEmpty(rawLocked)
                ? []
                : JsonSerializer.Deserialize<List<string>>(rawLocked) ?? [];

            result = new QualityStateEvent(
                Get("selected"),
                options,
                locked,
                Get("loggedIn") == "1",
                Get("busy") == "1"
            );
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public bool TryParseMedia(out MediaEvent? media)
    {
        media = null;
        if (Kind != "media")
        {
            return false;
        }

        var name = Get("name");
        if (!ProtocolContracts.PipeNameRegex.IsMatch(name))
        {
            return false;
        }

        var offset = long.TryParse(Get("offset"), out var parsedOffset) ? parsedOffset : 0;
        var isArchive = Get("archive") == "1";
        media = new MediaEvent(name, offset, isArchive);
        return true;
    }

    public bool TryParseTimeline(out TimelineEvent? timeline)
    {
        timeline = null;
        if (Kind != "time")
        {
            return false;
        }

        if (
            !long.TryParse(Get("first"), out var first)
            || !long.TryParse(Get("last"), out var last)
            || !long.TryParse(Get("current"), out var current)
            || last < first
        )
        {
            return false;
        }

        var state = Get("state");
        if (!string.IsNullOrEmpty(state) && !ProtocolContracts.ValidTimelineStates.Contains(state))
        {
            return false;
        }

        timeline = new TimelineEvent(first, last, current, state, Get("ended") == "1");
        return true;
    }

    public bool TryValidateRoom(int expectedSite, out Uri? canonicalUrl)
    {
        canonicalUrl = null;
        if (Kind != "room" || expectedSite < 0 || expectedSite >= RoomLink.Platforms.Count)
        {
            return false;
        }

        var platform = RoomLink.Platforms[expectedSite];
        if (!string.Equals(Get("site"), platform.Code, StringComparison.Ordinal))
        {
            return false;
        }

        var urlText = Get("url");
        if (string.IsNullOrEmpty(urlText))
        {
            return true;
        }

        if (urlText.StartsWith(platform.BaseUrl, StringComparison.Ordinal) && Uri.TryCreate(urlText, UriKind.Absolute, out var uri))
        {
            canonicalUrl = uri;
        }

        return true;
    }
}

public enum BroadcastStatus
{
    Live,
    Offline,
    Replay,
    Unknown,
    Checking,
}

public sealed record StatusResult(string Address, BroadcastStatus Status, string AuthorName = "");

public static class ProtocolParsers
{
    public static BridgeEvent? TryParseStringMapEvent(ReadOnlySpan<byte> utf8Line)
    {
        if (utf8Line.IsEmpty)
        {
            return null;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8Line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return null;
                }

                var key = reader.GetString();
                if (key is null || !reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    return null;
                }

                fields[key] = reader.GetString() ?? string.Empty;
            }

            if (reader.Read())
            {
                return null;
            }

            if (!fields.TryGetValue("kind", out var kind) || string.IsNullOrEmpty(kind))
            {
                return null;
            }

            return new BridgeEvent(kind, fields);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static StatusResult? TryParseStatusLine(ReadOnlySpan<byte> utf8Line)
    {
        if (utf8Line.IsEmpty)
        {
            return null;
        }

        try
        {
            var pair = JsonSerializer.Deserialize<List<string>>(utf8Line);
            if (pair is null || pair.Count is not (2 or 3) || string.IsNullOrEmpty(pair[0]))
            {
                return null;
            }

            var status = pair[1] switch
            {
                "live" => BroadcastStatus.Live,
                "offline" => BroadcastStatus.Offline,
                "replay" => BroadcastStatus.Replay,
                "unknown" => BroadcastStatus.Unknown,
                _ => (BroadcastStatus?)null,
            };

            var author = pair.Count == 3 ? pair[2]?.Trim() : null;
            return status.HasValue ? new StatusResult(pair[0], status.Value, author ?? string.Empty) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string SanitizeStdinLine(string raw)
    {
        return (raw ?? string.Empty).Replace("\n", " ", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal);
    }
}

public sealed class JsonLineReader<T>
    where T : class
{
    private readonly Func<ReadOnlySpan<byte>, T?> _parser;
    private readonly ArrayBufferWriter<byte> _buffer = new();

    public JsonLineReader(Func<ReadOnlySpan<byte>, T?> parser)
    {
        _parser = parser;
    }

    public IReadOnlyList<T> Feed(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
        {
            return Array.Empty<T>();
        }

        var results = new List<T>();
        while (!chunk.IsEmpty)
        {
            var newline = chunk.IndexOf((byte)'\n');
            if (newline < 0)
            {
                _buffer.Write(chunk);
                break;
            }

            // Complete lines can be parsed in place. Only a split line needs buffering.
            var line = chunk[..newline];
            if (_buffer.WrittenCount > 0)
            {
                _buffer.Write(line);
                line = _buffer.WrittenSpan;
            }

            if (!line.IsEmpty && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            var parsed = _parser(line);
            _buffer.Clear();
            if (parsed is not null)
            {
                results.Add(parsed);
            }

            chunk = chunk[(newline + 1)..];
        }

        return results;
    }
}
