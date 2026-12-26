using System.Security.Cryptography;
using Xunit;

namespace Livenook.Tests;

public sealed class MediaFixtureTests
{
    private static string MediaDir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "media");

    [Fact]
    public void MediaSamples_ExistMatchChecksumsAndHaveValidContainerHeaders()
    {
        var checksumFile = Path.Combine(MediaDir, "SHA256SUMS.txt");
        Assert.True(File.Exists(checksumFile), "Missing Fixtures/media/SHA256SUMS.txt");

        var entries = File.ReadAllLines(checksumFile)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Split("  ", 2, StringSplitOptions.None))
            .ToList();

        Assert.Equal(2, entries.Count);

        foreach (var entry in entries)
        {
            Assert.Equal(2, entry.Length);
            var expectedHash = entry[0].Trim().ToLowerInvariant();
            var fileName = entry[1].Trim();
            var fullPath = Path.Combine(MediaDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing media fixture: {fileName}");

            var bytes = File.ReadAllBytes(fullPath);
            Assert.True(bytes.Length > 1024, $"Unexpectedly small media fixture: {fileName}");
            var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            Assert.Equal(expectedHash, actualHash);

            if (fileName.EndsWith(".flv", StringComparison.OrdinalIgnoreCase))
            {
                // Matches bridge.py opened() and timeshift.py FLV header checks.
                Assert.Equal((byte)'F', bytes[0]);
                Assert.Equal((byte)'L', bytes[1]);
                Assert.Equal((byte)'V', bytes[2]);
                Assert.Equal(0x01, bytes[3]);
                Assert.Equal(0x05, bytes[4]);
            }
            else if (fileName.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            {
                // Matches bridge.py opened() MPEG-TS sync check (0x47 at byte 0 and byte 188).
                Assert.Equal(0x47, bytes[0]);
                Assert.Equal(0x47, bytes[188]);
            }
        }
    }
}
