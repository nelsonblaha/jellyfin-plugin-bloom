using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bloom.Models;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>A fixed, on-demand SDR rendition. Only the sharing server reads the original file.</summary>
internal sealed record SourceStream(int Width, int Height, long Duration)
{
    internal const string PlaylistSuffix = "/index.m3u8";
    // Exactly 300 AAC frames at 48 kHz, so segment boundaries land on sample boundaries.
    private const long SegmentTicks = 6400 * TimeSpan.TicksPerMillisecond;
    private static readonly SemaphoreSlim Encoders = new(2, 2);

    // Fold a sub-second tail into the previous segment. Container durations can include audio padding.
    internal int Count => Math.Max(1, (int)((Duration + SegmentTicks - TimeSpan.TicksPerSecond) / SegmentTicks));

    internal static SourceStream? FromCatalog(CatalogItem item) =>
        Create(item.Width, item.Height, item.VideoRange, item.Container, item.Size, item.RunTimeTicks);

    internal static SourceStream? Create(int? width, int? height, string? range, string? container, long? bytes, long? ticks)
    {
        if (width is not (>= 2 and <= 8192) || height is not (>= 2 and <= 8192)
            || range != "SDR" || container?.ToLowerInvariant() is not ("mkv" or "matroska" or "mp4" or "m4v")
            || ticks is not (>= TimeSpan.TicksPerSecond and <= TimeSpan.TicksPerDay)
            || bytes is null || bytes.Value * 8.0 <= 6_000_000 * (ticks.Value / (double)TimeSpan.TicksPerSecond))
        {
            return null;
        }

        var scale = Math.Min(1, Math.Min(1280.0 / width.Value, 720.0 / height.Value));
        static int Even(double n) => Math.Max(2, (int)Math.Round(n / 2) * 2);
        return new SourceStream(Even(width.Value * scale), Even(height.Value * scale), ticks.Value);
    }

    // Only adjust the receiving side's copy. Keep the file size for exact-copy matching and sidecar subtitles.
    internal static void SelectVariant(CatalogItem item)
    {
        if (FromCatalog(item) is not { } stream)
        {
            item.OffersHls720 = false;
            return;
        }

        item.Width = stream.Width;
        item.Height = stream.Height;
        item.VideoCodec = "h264";
        item.VideoIndex = 0;
        item.Container = "mpegts";
        var audio = item.Tracks?.Where(t => t?.Type == "Audio").MinBy(t => t.Index);
        item.Tracks = audio is null ? [] :
            [new CatalogTrack { Type = "Audio", Index = 1, Codec = "aac", Channels = 2, Layout = "stereo", Language = audio.Language, Default = true }];
    }

    internal static Uri OriginalUrl(Uri url)
    {
        // Downloads need a seekable file, not the HLS manifest.
        var path = url.AbsolutePath;
        return path.Contains("/Bloom/Peer/Stream/", StringComparison.Ordinal) && path.EndsWith(PlaylistSuffix, StringComparison.Ordinal)
            ? new UriBuilder(url) { Path = path[..^PlaylistSuffix.Length] }.Uri
            : url;
    }

    internal string Playlist(string peer, string token)
    {
        var query = $"?p={Uri.EscapeDataString(peer)}&t={Uri.EscapeDataString(token)}";
        var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:7\n#EXT-X-MEDIA-SEQUENCE:0\n");
        for (var i = 0; i < Count; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{Length(i):0.000},\n{i}.ts{query}\n");
        }

        return text.Append("#EXT-X-ENDLIST\n").ToString();
    }

    internal double Length(int segment) => segment == Count - 1
        ? (Duration - (segment * SegmentTicks)) / (double)TimeSpan.TicksPerSecond : SegmentTicks / (double)TimeSpan.TicksPerSecond;

    internal async Task<byte[]?> EncodeAsync(string encoder, string path, int segment, CancellationToken cancellationToken)
    {
        if (segment < 0 || segment >= Count)
        {
            throw new ArgumentOutOfRangeException(nameof(segment));
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("A local media path is required.", nameof(path));
        }

        if (!await Encoders.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var start = (segment * SegmentTicks) / (decimal)TimeSpan.TicksPerSecond;
            var config = new ProcessStartInfo(encoder)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                ArgumentList =
                {
                    "-nostdin", "-loglevel", "quiet", "-protocol_whitelist", "file",
                    "-format_whitelist", "matroska,webm,mov,mp4,m4a,3gp,3g2,mj2",
                    "-threads", "4", "-ss", start.ToString(CultureInfo.InvariantCulture), "-i", path, "-t", Length(segment).ToString(CultureInfo.InvariantCulture),
                    "-map", "0:V:0", "-map", "0:a:0?", "-sn", "-dn", "-map_metadata", "-1",
                    "-filter_threads", "2", "-vf", FormattableString.Invariant($"scale={Width}:{Height}:flags=fast_bilinear"),
                    "-c:v", "libx264", "-threads", "4", "-preset", "veryfast", "-pix_fmt", "yuv420p",
                    // FFmpeg seeks to a keyframe inside the chosen HLS segment. Keep those close together.
                    "-bf", "0", "-force_key_frames", "expr:gte(t,n_forced*0.5)",
                    "-b:v", "4000k", "-maxrate", "4800k", "-bufsize", "2000k",
                    "-c:a", "aac", "-ac", "2", "-b:a", "160k", "-ar", "48000",
                    // Discard each AAC encoder's priming frame. Keep DTS positive even for the first GOP.
                    "-bsf:a", @"noise=drop=eq(n\,0)", "-output_ts_offset", (start + 1).ToString(CultureInfo.InvariantCulture),
                    "-mpegts_flags", "+initial_discontinuity", "-muxdelay", "0", "-f", "mpegts", "pipe:1"
                }
            };
            using var process = Process.Start(config) ?? throw new IOException("Could not start the media encoder.");
            try
            {
                // Bound output even for malformed media. Never hand a partial segment to the receiver.
                using var data = new MemoryStream();
                var buffer = new byte[65536];
                int read;
                while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (data.Length + read > 8 * 1024 * 1024)
                    {
                        throw new IOException("Segment exceeds the output limit.");
                    }

                    data.Write(buffer, 0, read);
                }

                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return process.ExitCode == 0 && data.Length > 0 ? data.ToArray() : throw new IOException("Encoding failed.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Encoders.Release();
        }
    }
}
