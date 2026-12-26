using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Livenook.Core;
using Livenook.Core.Protocol;
using Xunit;

namespace Livenook.Tests;

public sealed class ProtocolAndFixtureTests
{
    private sealed record CommandCase(string Op, string Value, string? ExpectedJson);

    private sealed record CommandsFixture(List<CommandCase> Commands);

    private sealed record FramingFixture(
        string Utf8SplitLine,
        int Utf8SplitByteOffset,
        string StickyLines,
        string CrlfLines,
        string BadLineRecovery
    );

    private sealed record AuthCommandCase(string Op, string ExpectedJson);

    private sealed record AuthFixture(
        List<AuthCommandCase> AuthCommands,
        List<Dictionary<string, string>> AuthEvents
    );

    private sealed record StatusExpected(string Address, string Status);

    private sealed record StatusFixture(
        List<string> InputAddresses,
        List<string> OutputLines,
        List<StatusExpected> ExpectedParsed
    );

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static string FixturePath(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "docs", "架构与协议.md")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing docs/架构与协议.md");
    }

    private static List<string[]> ReadProtocolTable(string docText, string firstColumn)
    {
        var headerRegex = new Regex(
            $@"^\|\s*{Regex.Escape(firstColumn)}\s*\|.*$",
            RegexOptions.Multiline
        );
        var match = headerRegex.Match(docText);
        Assert.True(match.Success, $"Missing protocol table: {firstColumn}");

        var rows = new List<string[]>();
        var lines = docText[match.Index..].Split('\n');
        for (var i = 2; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith('|'))
            {
                break;
            }

            var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            rows.Add(cells);
        }

        return rows;
    }

    [Fact]
    public void Contracts_MatchRepositoryProtocolDocTables()
    {
        var docText = File.ReadAllText(Path.Combine(FindRepoRoot(), "docs", "架构与协议.md"), Encoding.UTF8);

        var platformRows = ReadProtocolTable(docText, "下标");
        Assert.Equal(RoomLink.Platforms.Count, platformRows.Count);
        for (var i = 0; i < RoomLink.Platforms.Count; i++)
        {
            var p = RoomLink.Platforms[i];
            Assert.Equal(p.Index.ToString(), platformRows[i][0]);
            Assert.Equal(p.Name, platformRows[i][1]);
            Assert.Equal($"`{p.Code}`", platformRows[i][2]);
            Assert.Equal($"`{p.BaseUrl}`", platformRows[i][3]);
        }

        var docCommands = ReadProtocolTable(docText, "`op`")
            .Select(r => r[0].Trim('`'))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(ProtocolContracts.PlaybackCommands, docCommands);

        var docEvents = ReadProtocolTable(docText, "`kind`")
            .Select(r => r[0].Trim('`'))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(ProtocolContracts.PlaybackEvents, docEvents);
    }

    [Fact]
    public void PlaybackCommands_CoverAllSixOpsAndValidateLineLimits()
    {
        var fixture = JsonSerializer.Deserialize<CommandsFixture>(
            File.ReadAllText(FixturePath("protocol-commands.json")),
            JsonOptions
        )!;

        var seenOps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in fixture.Commands)
        {
            seenOps.Add(item.Op);
            var cmd = new BridgeCommand(item.Op, item.Value);
            var line = cmd.ToJsonLine();
            if (item.ExpectedJson is not null)
            {
                Assert.Equal(item.ExpectedJson, line);
            }

            using var doc = JsonDocument.Parse(line);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
            Assert.Equal(item.Op, doc.RootElement.GetProperty("op").GetString());
            Assert.Equal(item.Value, doc.RootElement.GetProperty("value").GetString());

            var bytes = cmd.ToUtf8LineBytes();
            Assert.Equal((byte)'\n', bytes[^1]);
        }

        Assert.Equal(ProtocolContracts.PlaybackCommands, seenOps.OrderBy(x => x, StringComparer.Ordinal).ToArray());

        var authLogin = BridgeCommand.AuthLogin("{\"cookie\":\"SESSDATA=demo\"}", "10000");
        using (var outer = JsonDocument.Parse(authLogin.ToJsonLine()))
        {
            Assert.Equal("auth", outer.RootElement.GetProperty("op").GetString());
            using var inner = JsonDocument.Parse(outer.RootElement.GetProperty("value").GetString()!);
            Assert.Equal("{\"cookie\":\"SESSDATA=demo\"}", inner.RootElement.GetProperty("payload").GetString());
            Assert.Equal("10000", inner.RootElement.GetProperty("wanted").GetString());
        }

        var oversized = new BridgeCommand("quality", new string('a', ProtocolContracts.MaxCommandLineLength));
        Assert.Throws<InvalidOperationException>(() => oversized.ToJsonLine());
    }

    [Fact]
    public void PlaybackEventsFixture_CoversAllFourteenKindsAndNestedJsonArrays()
    {
        var rawBytes = File.ReadAllBytes(FixturePath("protocol-events.jsonl"));
        var reader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        var events = reader.Feed(rawBytes);

        Assert.Equal(14, events.Count);
        var kinds = events.Select(e => e.Kind).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(ProtocolContracts.PlaybackEvents, kinds);

        var byKind = events.ToDictionary(e => e.Kind, StringComparer.Ordinal);

        Assert.True(byKind["room"].TryValidateRoom(0, out var canonicalUrl));
        Assert.Equal("https://live.douyin.com/539114694446", canonicalUrl?.AbsoluteUri);
        Assert.False(byKind["room"].TryValidateRoom(1, out _));

        Assert.Equal("晴空示例", byKind["info"].Get("name"));
        Assert.Equal("夜间测试直播间", byKind["info"].Get("title"));

        Assert.True(byKind["chooseKS"].TryParseKuaishouChoices(out var ksChoices));
        Assert.Equal(2, ksChoices.Count);
        Assert.Equal("sample_ks_1", ksChoices[0].AnchorId);
        Assert.Equal("小南", ksChoices[0].Name);
        Assert.Equal("测试标题一", ksChoices[0].Title);

        Assert.True(byKind["quality"].TryParseQuality(out var quality));
        Assert.NotNull(quality);
        Assert.Equal("250", quality!.Selected);
        Assert.Equal(3, quality.Options.Count);
        Assert.Equal(["10000", "400"], quality.Locked);
        Assert.False(quality.LoggedIn);
        Assert.False(quality.Busy);

        Assert.Equal("bili", byKind["auth"].Get("site"));
        Assert.Contains("synthetic_demo", byKind["auth"].Get("payload"));

        Assert.True(byKind["media"].TryParseMedia(out var media));
        Assert.NotNull(media);
        Assert.Equal("0123456789abcdef01234567", media!.Name);
        Assert.Equal(11000, media.OffsetMs);
        Assert.True(media.IsArchive);

        Assert.True(byKind["time"].TryParseTimeline(out var timeline));
        Assert.NotNull(timeline);
        Assert.Equal(0, timeline!.FirstMs);
        Assert.Equal(61000, timeline.LastMs);
        Assert.Equal(59000, timeline.CurrentMs);
        Assert.Equal("play", timeline.State);
        Assert.False(timeline.Ended);

        Assert.Equal(string.Empty, byKind["chatStatus"].Get("text"));
        Assert.Equal("观众甲", byKind["msg"].Get("name"));
        Assert.Equal("画面清晰，测试弹幕", byKind["msg"].Get("text"));
    }

    [Fact]
    public void NestedOptions_IgnoreMalformedQualityPairsAndRejectIncompleteKuaishouChoices()
    {
        var quality = new BridgeEvent("quality", new Dictionary<string, string>
        {
            ["options"] = """[null,["sd",null],["hd","高清"]]""",
        });
        Assert.True(quality.TryParseQuality(out var parsed));
        Assert.Equal(new QualityOption("hd", "高清"), Assert.Single(parsed!.Options));

        var choices = new BridgeEvent("chooseKS", new Dictionary<string, string>
        {
            ["options"] = """[["first","主播","标题"],null]""",
        });
        Assert.False(choices.TryParseKuaishouChoices(out var candidates));
        Assert.Empty(candidates);
    }

    [Fact]
    public void Framing_PreservesSplitTailAfterCompleteLinesAndSplitCrlf()
    {
        var reader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        var data = Encoding.UTF8.GetBytes("{\"kind\":\"msg\",\"text\":\"测试\"}\r\n{\"kind\":\"time\"}\n");
        for (var split = 0; split <= data.Length; split++)
        {
            var events = reader.Feed(data.AsSpan(0, split)).Concat(reader.Feed(data.AsSpan(split))).ToList();
            Assert.Equal(2, events.Count);
            Assert.Equal("测试", events[0].Get("text"));
            Assert.Equal("time", events[1].Kind);
        }
    }

    [Fact]
    public void FramingCases_HandleUtf8MultiByteSplitsStickyLinesCrlfAndBadLineRecovery()
    {
        var framing = JsonSerializer.Deserialize<FramingFixture>(
            File.ReadAllText(FixturePath("protocol-framing.json")),
            JsonOptions
        )!;

        // 1. Multi-byte UTF-8 Chinese characters split mid-character across chunks
        var utf8Bytes = Encoding.UTF8.GetBytes(framing.Utf8SplitLine);
        Assert.True(framing.Utf8SplitByteOffset > 0 && framing.Utf8SplitByteOffset < utf8Bytes.Length);

        var splitReader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        Assert.Empty(splitReader.Feed(utf8Bytes.AsSpan(0, framing.Utf8SplitByteOffset)));
        var splitEvents = splitReader.Feed(utf8Bytes.AsSpan(framing.Utf8SplitByteOffset));
        Assert.Single(splitEvents);
        Assert.Equal("msg", splitEvents[0].Kind);
        Assert.Equal("晴空测试", splitEvents[0].Get("name"));
        Assert.Equal("中文跨字节拆分验证🎬", splitEvents[0].Get("text"));

        // Also feed 1 byte at a time across every UTF-8 continuation byte.
        var byteByByteReader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        var collected = new List<BridgeEvent>();
        for (var i = 0; i < utf8Bytes.Length; i++)
        {
            collected.AddRange(byteByByteReader.Feed(utf8Bytes.AsSpan(i, 1)));
        }

        Assert.Single(collected);
        Assert.Equal("中文跨字节拆分验证🎬", collected[0].Get("text"));

        // 2. Two coalesced JSON lines in one chunk
        var stickyReader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        var stickyEvents = stickyReader.Feed(Encoding.UTF8.GetBytes(framing.StickyLines));
        Assert.Equal(2, stickyEvents.Count);
        Assert.Equal("status", stickyEvents[0].Kind);
        Assert.Equal("time", stickyEvents[1].Kind);

        // 3. CRLF endings
        var crlfReader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        var crlfEvents = crlfReader.Feed(Encoding.UTF8.GetBytes(framing.CrlfLines));
        Assert.Equal(2, crlfEvents.Count);
        Assert.Equal("chatStatus", crlfEvents[0].Kind);
        Assert.Equal("msg", crlfEvents[1].Kind);
        Assert.Equal("回车换行兼容", crlfEvents[1].Get("text"));

        // 4. Bad lines (invalid JSON, non-string integer/array values, empty line) recover cleanly
        var recoveryReader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        var recovered = recoveryReader.Feed(Encoding.UTF8.GetBytes(framing.BadLineRecovery));
        Assert.Equal(2, recovered.Count);
        Assert.Equal("status", recovered[0].Kind);
        Assert.Equal("第一条", recovered[0].Get("text"));
        Assert.Equal("time", recovered[1].Kind);
        Assert.True(recovered[1].TryParseTimeline(out var recoveredTime));
        Assert.Equal(4800, recoveredTime!.CurrentMs);
    }

    [Fact]
    public void AuthProtocolFixture_CoversCommandsAndEvents()
    {
        var fixture = JsonSerializer.Deserialize<AuthFixture>(
            File.ReadAllText(FixturePath("auth-protocol.json")),
            JsonOptions
        )!;

        var seenCommands = new List<string>();
        foreach (var item in fixture.AuthCommands)
        {
            var cmd = new AuthCommand(item.Op);
            Assert.Equal(item.ExpectedJson, cmd.ToJsonLine());
            seenCommands.Add(item.Op);
        }

        Assert.Equal(ProtocolContracts.AuthCommands, seenCommands.OrderBy(x => x, StringComparer.Ordinal).ToArray());

        var reader = new JsonLineReader<BridgeEvent>(ProtocolParsers.TryParseStringMapEvent);
        var sb = new StringBuilder();
        foreach (var ev in fixture.AuthEvents)
        {
            sb.Append(JsonSerializer.Serialize(ev)).Append('\n');
        }

        var parsed = reader.Feed(Encoding.UTF8.GetBytes(sb.ToString()));
        Assert.Equal(fixture.AuthEvents.Count, parsed.Count);
        Assert.Equal(
            ProtocolContracts.AuthEvents,
            parsed.Select(e => e.Kind).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray()
        );
    }

    [Fact]
    public void StatusProtocol_AllowsAnOptionalAuthorAndRejectsExtraFields()
    {
        var legacy = ProtocolParsers.TryParseStatusLine("""["room","live"]"""u8);
        Assert.Equal(new StatusResult("room", BroadcastStatus.Live), legacy);
        var result = ProtocolParsers.TryParseStatusLine("""["room","offline"," 测试主播 "]"""u8);
        Assert.Equal(new StatusResult("room", BroadcastStatus.Offline, "测试主播"), result);
        Assert.Null(ProtocolParsers.TryParseStatusLine("""["room","live","name","extra"]"""u8));
    }

    [Fact]
    public void StatusProtocolFixture_ParsesValidPairsAndSkipsMalformedRows()
    {
        var fixture = JsonSerializer.Deserialize<StatusFixture>(
            File.ReadAllText(FixturePath("status-protocol.json")),
            JsonOptions
        )!;

        Assert.Equal(5, fixture.InputAddresses.Count);
        foreach (var addr in fixture.InputAddresses)
        {
            Assert.NotNull(RoomLink.Parse(addr));
        }

        var reader = new JsonLineReader<StatusResult>(ProtocolParsers.TryParseStatusLine);
        var streamPayload = string.Join("\n", fixture.OutputLines) + "\n";
        var parsed = reader.Feed(Encoding.UTF8.GetBytes(streamPayload));

        Assert.Equal(fixture.ExpectedParsed.Count, parsed.Count);
        for (var i = 0; i < fixture.ExpectedParsed.Count; i++)
        {
            Assert.Equal(fixture.ExpectedParsed[i].Address, parsed[i].Address);
            Assert.Equal(Enum.Parse<BroadcastStatus>(fixture.ExpectedParsed[i].Status), parsed[i].Status);
        }
    }
}
