using System.Diagnostics;
using System.Text.Json;
using Livenook.Platform;

await using var playback = new VlcPlayback();
var player = playback.Initialize(["--no-audio", "--vout=dummy", "--avcodec-hw=none"]);
Console.WriteLine("READY");
Console.Out.Flush();
var watch = Stopwatch.StartNew();
if (!await playback.StartAsync(args.Single()))
{
    throw new InvalidOperationException("Cannot play the named pipe");
}

using var media = player.Media ?? throw new InvalidOperationException("No active media");
long first = 0, last = 0, gap = 0, clock = 0, bytes = 0;
uint width = 0, height = 0;
int frames = 0;
while (watch.ElapsedMilliseconds < 10_000)
{
    await Task.Delay(10);
    var now = watch.ElapsedMilliseconds;
    var stats = await playback.GetStatsAsync() ?? throw new InvalidOperationException("Media lost");
    if (stats.HasError)
    {
        throw new InvalidOperationException("VLC playback failed");
    }

    bytes = Math.Max(bytes, stats.ReceivedBytes);
    if (stats.Ended) break;
    if (stats.Width > 0 && stats.Height > 0)
    {
        width = stats.Width;
        height = stats.Height;
    }

    clock = Math.Max(clock, stats.TimeMs);
    var displayed = media.Statistics.DisplayedPictures;
    if (displayed > frames)
    {
        if (first == 0) first = now;
        else gap = Math.Max(gap, now - last);
        last = now;
        frames = displayed;
    }
}

long stop = watch.ElapsedMilliseconds;
await playback.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
stop = watch.ElapsedMilliseconds - stop;
if (await playback.GetStatsAsync() is not null)
{
    throw new InvalidOperationException("Media still active after stop");
}

using var current = Process.GetCurrentProcess();
Console.WriteLine(JsonSerializer.Serialize(new
{
    first_ms = first, gap_ms = gap, frames, clock_ms = clock, observed_bytes = bytes,
    peak_kib = current.PeakWorkingSet64 / 1024, width, height, stop_ms = stop,
}));
