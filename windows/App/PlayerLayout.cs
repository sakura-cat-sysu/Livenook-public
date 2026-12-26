namespace Livenook.App;

// Layout uses XAML's effective pixels. Only native window bounds use physical pixels.
internal readonly record struct PlayerLayout(double StageWidth)
{
    public bool Compact => StageWidth < 666;
    public bool Overflow => StageWidth < 480;
    public bool ShowHistory => StageWidth >= 600;
    public bool ShowPositionInToolbar => StageWidth >= 330;

    // Reserve space for transport, time, icons and a long quality label before expanding volume.
    public double VolumeWidth => Math.Clamp(StageWidth - 440, 40, 80);
    public double QualityWidth => !ShowPositionInToolbar ? 28 : Compact ? 44 : 72;

    public static double SidebarWidth(double clientWidth) =>
        Math.Min(Math.Floor(clientWidth / 2), Math.Clamp(Math.Round(clientWidth / 3), 304, 372));

    public static double CaptionPadding(int rightInset, double scale) => Math.Ceiling(rightInset / scale);
}
