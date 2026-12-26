using System.Security.Cryptography;
using System.Text;

namespace UCut.Media;

/// <summary>
/// The Windows player inside UClip does not reliably pick track 1 when a clip has several audio tracks
/// (mix + own OBS tracks + music for Premiere), so it sometimes plays only one of the separate tracks.
/// For playing inside UClip it gets a copy with exactly one track: track 1 when that is the mix, otherwise all tracks mixed
/// (old clips). The clip itself is not touched. Copies live in a cache that keeps only the newest ones.
/// </summary>
public static class PlayerPreview
{
    public const string MixTrackName = "Mix (alles)";

    public static string DefaultCacheFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UCut", "cache", "preview");

    /// <summary>
    /// The file to play: a copy with exactly one sound track, brought to -14 LUFS (older clips came out at -22 to -30 LUFS
    /// and sounded silent in UClip and on the tablet). The picture is copied, not encoded. Clips without sound play as they are.
    /// </summary>
    public static async Task<string> GetAsync(Ffmpeg ffmpeg, string video, string? cacheFolder = null, int keep = 40, CancellationToken ct = default)
    {
        var info = await ffmpeg.ProbeAsync(video, ct).ConfigureAwait(false);
        if (info.AudioTracks.Count == 0)
        {
            return video;
        }

        var folder = cacheFolder ?? DefaultCacheFolder;
        Directory.CreateDirectory(folder);
        var file = new FileInfo(video);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"loud1|{file.FullName.ToUpperInvariant()}|{file.LastWriteTimeUtc.Ticks}|{file.Length}")))[..24];
        var preview = Path.Combine(folder, key + ".mp4");
        if (File.Exists(preview))
        {
            File.SetLastWriteTimeUtc(preview, DateTime.UtcNow);
            return preview;
        }

        var tmp = preview + ".tmp.mp4";
        await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath, PlayArgs(info, video, tmp), ct: ct).ConfigureAwait(false);
        File.Move(tmp, preview, overwrite: true);
        Trim(folder, keep);
        return preview;
    }

    /// <summary>Loudness for the playing copies (the clip files themselves are not touched).</summary>
    internal const string Loud = "loudnorm=I=-14:TP=-1.5:LRA=11,aresample=48000";

    /// <summary>The one sound track for playing: track 1 when that is the mix, otherwise all tracks mixed; then made loud.</summary>
    internal static string AudioFilter(VideoInfo info) =>
        info.AudioTracks.Count == 1 || info.AudioTracks[0] == MixTrackName
            ? $"[0:a:0]{Loud}[a]"
            : Ffmpeg.MixFilter(info.AudioTracks.Count, "[m]") + $";[m]{Loud}[a]";

    internal static List<string> PlayArgs(VideoInfo info, string video, string output) =>
        ["-v", "error", "-y", "-i", video, "-filter_complex", AudioFilter(info), "-map", "0:v:0", "-map", "[a]",
         "-c:v", "copy", "-c:a", "aac", "-b:a", "160k", "-ac", "2", "-movflags", "+faststart", output];

    /// <summary>
    /// Light copy for the cut room player: about 960 pixels high, 30 frames per second, a key frame every half second
    /// (so jumping around is instant) and exactly one sound track with everything mixed. The Windows player stutters on
    /// full-size 60 fps recordings and plays no sound when the first of several tracks is silent. Same length, so all
    /// times stay the same.
    /// </summary>
    public static async Task<string> GetEditAsync(Ffmpeg ffmpeg, string video, string? cacheFolder = null, int keep = 10, CancellationToken ct = default)
    {
        var info = await ffmpeg.ProbeAsync(video, ct).ConfigureAwait(false);
        var folder = Path.Combine(cacheFolder ?? DefaultCacheFolder, "schnitt");
        Directory.CreateDirectory(folder);
        var file = new FileInfo(video);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"edit3|{file.FullName.ToUpperInvariant()}|{file.LastWriteTimeUtc.Ticks}|{file.Length}")))[..24];
        var preview = Path.Combine(folder, key + ".mp4");
        if (File.Exists(preview))
        {
            File.SetLastWriteTimeUtc(preview, DateTime.UtcNow);
            return preview;
        }

        var tmp = preview + ".tmp.mp4";
        await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath, EditArgs(info, video, tmp), ct: ct).ConfigureAwait(false);
        File.Move(tmp, preview, overwrite: true);
        Trim(folder, keep);
        return preview;
    }

    internal static List<string> EditArgs(VideoInfo info, string video, string output)
    {
        var portrait = info.Height >= info.Width;
        var scale = portrait ? "scale=-2:'min(960,ih)'" : "scale='min(960,iw)':-2";
        List<string> args = ["-v", "error", "-y", "-i", video];
        if (info.AudioTracks.Count == 0)
        {
            args.AddRange(["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-map", "0:v:0", "-map", "1:a:0", "-shortest"]);
        }
        else
        {
            args.AddRange(["-filter_complex", AudioFilter(info), "-map", "0:v:0", "-map", "[a]"]);
        }

        args.AddRange(["-vf", $"{scale},fps=30,format=yuv420p", "-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-g", "15", "-keyint_min", "15",
                       "-threads", Gentle.EncoderThreads, "-c:a", "aac", "-b:a", "160k", "-ac", "2", "-movflags", "+faststart", output]);
        return args;
    }

    private static void Trim(string folder, int keep)
    {
        foreach (var old in new DirectoryInfo(folder).GetFiles("*.mp4").OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep))
        {
            try
            {
                old.Delete();
            }
            catch (IOException)
            {
                // still playing: next time
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
