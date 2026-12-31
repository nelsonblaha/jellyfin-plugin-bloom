using System.Text.Json;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class SourceStreamTests
{
    [Fact]
    public void OldPeersAndCatalogsKeepTheirOriginals()
    {
        Assert.False(JsonSerializer.Deserialize<PeerRecord>("{}", Json.Options)!.BandwidthSaver);
        var item = JsonSerializer.Deserialize<CatalogItem>("{}", Json.Options)!;
        Assert.False(item.OffersHls720);
        Assert.DoesNotContain("offersHls720", JsonSerializer.Serialize(item, Json.Options));
    }

    [Theory]
    [InlineData(3840, 1600, 1280, 534)]
    [InlineData(1920, 1080, 1280, 720)]
    [InlineData(1080, 1920, 404, 720)]
    [InlineData(640, 360, 640, 360)]
    public void FitsTheScreenWithoutUpscaling(int width, int height, int expectedWidth, int expectedHeight)
    {
        var stream = SourceStream.Create(width, height, "SDR", "MKV", 7_500_001, TimeSpan.FromSeconds(10).Ticks);
        Assert.NotNull(stream);
        Assert.Equal((expectedWidth, expectedHeight), (stream.Width, stream.Height));
    }

    [Theory]
    [InlineData("SDR", "mp4", 7500000, 10)]
    [InlineData("SDR", "mp4", 8000000, 0)]
    [InlineData("SDR", "mp4", long.MaxValue, 86401)]
    [InlineData("SDR", "strm", 8000000, 10)]
    [InlineData("HDR10", "mkv", 8000000, 10)]
    [InlineData("Unknown", "mkv", 8000000, 10)]
    [InlineData(null, "mkv", 8000000, 10)]
    public void AvoidsUnsupportedOrLowRateSources(string? range, string container, long size, int seconds)
    {
        Assert.Null(SourceStream.Create(1920, 1080, range, container, size, TimeSpan.FromSeconds(seconds).Ticks));
    }

    [Fact]
    public void ReceiverDescribesOnlyWhatIsInTheRendition()
    {
        var item = new CatalogItem
        {
            OffersHls720 = true,
            Width = 3840, Height = 2160, VideoRange = "SDR", VideoCodec = "hevc", Container = "mkv",
            Size = 32_000_000, RunTimeTicks = TimeSpan.FromSeconds(20).Ticks,
            Tracks =
            [
                new() { Type = "Subtitle", Index = 1 },
                new() { Type = "Audio", Index = 3, Language = "fra" },
                new() { Type = "Audio", Index = 2, Language = "eng" }
            ]
        };
        SourceStream.SelectVariant(item);
        Assert.Equal("h264", item.VideoCodec);
        Assert.Equal(720, item.Height);
        Assert.Equal(32_000_000, item.Size);
        var audio = Assert.Single(item.Tracks!);
        Assert.Equal("aac", audio.Codec);
        Assert.Equal("eng", audio.Language);
        Assert.Equal(1, audio.Index);
        Assert.Equal(2, audio.Channels);
    }

    [Theory]
    [InlineData(1000, 1)]
    [InlineData(6400, 1)]
    [InlineData(6410, 1)]
    [InlineData(7400, 2)]
    [InlineData(25000, 4)]
    [InlineData(86400000, 13500)]
    public void PlaylistCoversDurationAndKeepsCredentialsOnRelativeSegments(int milliseconds, int count)
    {
        var stream = new SourceStream(1280, 720, TimeSpan.FromMilliseconds(milliseconds).Ticks);
        Assert.Equal(count, stream.Count);
        Assert.Equal(milliseconds / 1000.0, Enumerable.Range(0, count).Sum(stream.Length), 5);
        string playlist = stream.Playlist("abc", "a&b");
        Assert.StartsWith("#EXTM3U\n", playlist);
        Assert.Contains("0.ts?p=abc&t=a%26b\n", playlist);
        Assert.Equal(count, playlist.Split(".ts?").Length - 1);
        Assert.EndsWith("#EXT-X-ENDLIST\n", playlist);
    }

    [Fact]
    public void DownloadsPreserveThePrefixAndQueryOfTheOriginal()
    {
        var original = new Uri("https://server.invalid/base/Bloom/Peer/Stream/123?p=abc&t=x%26y");
        var playback = new Uri("https://server.invalid/base/Bloom/Peer/Stream/123/index.m3u8?p=abc&t=x%26y");
        Assert.Equal(original, SourceStream.OriginalUrl(playback));
        Assert.Same(original, SourceStream.OriginalUrl(original));
        var other = new Uri("https://server.invalid/other/index.m3u8");
        Assert.Same(other, SourceStream.OriginalUrl(other));
    }

    [Fact]
    public async Task RejectsInvalidWorkBeforeStartingTheEncoder()
    {
        var stream = new SourceStream(1280, 720, TimeSpan.FromSeconds(15).Ticks);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => stream.EncodeAsync("", "", -1, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => stream.EncodeAsync("", "", stream.Count, default));
        await Assert.ThrowsAsync<ArgumentException>(() => stream.EncodeAsync("", "https://server.invalid/movie.mkv", 0, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.EncodeAsync("", Path.GetFullPath("movie.mkv"), 0, new CancellationToken(true)));
    }
}
