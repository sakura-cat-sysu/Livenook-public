using System.Text.Json;
using Livenook.Core;
using Xunit;

namespace Livenook.Tests;

public sealed class RoomLinkTests
{
    private sealed record PlatformFixture(int Index, string Name, string Code, string BaseUrl);

    private sealed record ValidLinkCase(
        string Label,
        string Input,
        int SelectedSite,
        int ExpectedSite,
        string ExpectedAddress,
        string ExpectedCode,
        string ExpectedDisplay
    );

    private sealed record KuaishouHomeCase(string Input, int SelectedSite);

    private sealed record InvalidLinkCase(string Label, string Input, int SelectedSite, string ExpectedError);

    private sealed record RoomLinksFixture(
        List<PlatformFixture> Platforms,
        List<ValidLinkCase> ValidCases,
        List<KuaishouHomeCase> KuaishouHomeCases,
        List<InvalidLinkCase> InvalidCases
    );

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static RoomLinksFixture LoadFixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "room-links.json");
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<RoomLinksFixture>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize room-links.json");
    }

    [Fact]
    public void Platforms_MatchFivePlatformContractOrderAndCodes()
    {
        var fixture = LoadFixture();
        Assert.Equal(5, fixture.Platforms.Count);
        Assert.Equal(fixture.Platforms.Count, RoomLink.Platforms.Count);

        for (var i = 0; i < fixture.Platforms.Count; i++)
        {
            var expected = fixture.Platforms[i];
            var actual = RoomLink.Platforms[i];
            Assert.Equal(expected.Index, actual.Index);
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.Code, actual.Code);
            Assert.Equal(expected.BaseUrl, actual.BaseUrl);
            Assert.Equal(actual, RoomLink.FindByCode(expected.Code));
        }
    }

    [Fact]
    public void ValidCases_ResolveCanonicalAddressSiteCodeAndDisplay()
    {
        var fixture = LoadFixture();
        Assert.NotEmpty(fixture.ValidCases);

        foreach (var item in fixture.ValidCases)
        {
            var resolved = RoomLink.ResolveInput(item.Input, item.SelectedSite);
            Assert.True(resolved.IsValid, $"Expected valid resolution for {item.Label}: {resolved.Error}");
            Assert.False(resolved.IsKuaishouHome, item.Label);
            Assert.NotNull(resolved.Link);
            Assert.Equal(item.ExpectedSite, resolved.TargetSite);
            Assert.Equal(item.ExpectedSite, resolved.Link!.Site);
            Assert.Equal(item.ExpectedAddress, resolved.Link.Address);
            Assert.Equal(item.ExpectedCode, resolved.Link.Code);
            Assert.Equal(item.ExpectedDisplay, resolved.Link.Display);
        }
    }

    [Fact]
    public void KuaishouHomeCases_DetectHomepageAndSwitchToKuaishouPlatform()
    {
        var fixture = LoadFixture();
        Assert.NotEmpty(fixture.KuaishouHomeCases);

        foreach (var item in fixture.KuaishouHomeCases)
        {
            var resolved = RoomLink.ResolveInput(item.Input, item.SelectedSite);
            Assert.True(resolved.IsValid, item.Input);
            Assert.True(resolved.IsKuaishouHome, item.Input);
            Assert.Equal(4, resolved.TargetSite);
            Assert.NotNull(resolved.Link);
            Assert.Equal(RoomLink.KuaishouHome, resolved.Link!.Address);
        }
    }

    [Fact]
    public void InvalidCases_ReturnExpectedErrorAndKeepSelectedSite()
    {
        var fixture = LoadFixture();
        Assert.NotEmpty(fixture.InvalidCases);

        foreach (var item in fixture.InvalidCases)
        {
            var resolved = RoomLink.ResolveInput(item.Input, item.SelectedSite);
            Assert.False(resolved.IsValid, $"Expected invalid resolution for {item.Label}");
            Assert.Null(resolved.Link);
            Assert.Equal(item.SelectedSite, resolved.TargetSite);
            Assert.Equal(Enum.Parse<RoomInputError>(item.ExpectedError), resolved.Error);
        }
    }
}
