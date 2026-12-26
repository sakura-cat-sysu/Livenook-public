using Livenook.App;
using Xunit;

namespace Livenook.Tests;

public sealed class PlayerLayoutTests
{
    [Theory]
    [InlineData(138, 1, 138)]
    [InlineData(171, 1.25, 137)]
    [InlineData(207, 1.5, 138)]
    [InlineData(276, 2, 138)]
    public void CaptionPaddingReservesNativeButtonsOnce(int inset, double scale, double expected)
    {
        var padding = PlayerLayout.CaptionPadding(inset, scale);
        Assert.Equal(expected, padding);
        Assert.InRange(padding * scale - inset, 0, scale);
    }

    [Theory]
    [InlineData(1224, 1.25, 326, true, false)]
    [InlineData(1224, 1.5, 304, true, false)]
    [InlineData(1224, 2, 304, true, true)]
    [InlineData(1440, 1, 372, false, false)]
    [InlineData(560, 1, 280, true, true)]
    public void LayoutUsesClientDipsAfterSidebar(double pixels, double scale, double sidebar, bool compact, bool overflow)
    {
        var width = pixels / scale;
        Assert.Equal(sidebar, PlayerLayout.SidebarWidth(width));
        var layout = new PlayerLayout(width - sidebar);
        Assert.Equal(compact, layout.Compact);
        Assert.Equal(overflow, layout.Overflow);
    }

    [Fact]
    public void NarrowStageKeepsSeekFeedbackBesideTheSlider()
    {
        Assert.False(new PlayerLayout(273.6).ShowPositionInToolbar);
        Assert.True(new PlayerLayout(330).ShowPositionInToolbar);
        Assert.True(new PlayerLayout(479).Overflow);
        Assert.False(new PlayerLayout(480).Overflow);
        Assert.False(new PlayerLayout(599).ShowHistory);
        Assert.True(new PlayerLayout(600).ShowHistory);
        Assert.True(new PlayerLayout(665).Compact);
        Assert.False(new PlayerLayout(666).Compact);
    }

    [Fact]
    public void ControlWidthsStayBoundedWhileResizing()
    {
        for (var width = 270; width <= 1440; width++)
        {
            var layout = new PlayerLayout(width);
            Assert.InRange(layout.VolumeWidth, 40, 80);
            Assert.InRange(layout.QualityWidth, 28, 72);
            Assert.True(layout.VolumeWidth >= new PlayerLayout(width - 1).VolumeWidth);
            Assert.True(layout.QualityWidth >= new PlayerLayout(width - 1).QualityWidth);
        }
    }
}
