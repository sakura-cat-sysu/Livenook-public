namespace Livenook.Core;

public readonly record struct WindowBounds(int X, int Y, int Width, int Height)
{
    public WindowBounds FitInside(WindowBounds workArea)
    {
        var width = Math.Min(Width, workArea.Width);
        var height = Math.Min(Height, workArea.Height);
        return new WindowBounds(
            Math.Clamp(X, workArea.X, workArea.X + workArea.Width - width),
            Math.Clamp(Y, workArea.Y, workArea.Y + workArea.Height - height),
            width,
            height
        );
    }
}

public sealed record PlayerPreferences
{
    public const int DefaultVolume = 65;
    private const string FileName = "播放器设置.json";

    public int RememberedVolume { get; init; } = DefaultVolume;
    public bool IsMuted { get; init; }
    public WindowBounds? NormalWindow { get; init; }
    public bool IsMaximized { get; init; }
    public WindowBounds? MiniWindow { get; init; }

    public static PlayerPreferences Load(string? path = null) =>
        LocalJsonFile.ReadSettings<PlayerPreferences>(path ?? LocalJsonFile.DefaultPath(FileName)) ?? new();

    public void Save(string? path = null) =>
        LocalJsonFile.SaveSettings(path ?? LocalJsonFile.DefaultPath(FileName), this);
}
