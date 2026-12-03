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

    /// <summary>The file to play: the clip itself when it has one audio track or less, otherwise a one-track copy.</summary>
    public static async Task<string> GetAsync(Ffmpeg ffmpeg, string video, string? cacheFolder = null, int keep = 40, CancellationToken ct = default)
    {
        var info = await ffmpeg.ProbeAsync(video, ct).ConfigureAwait(false);
        if (info.AudioTracks.Count <= 1)
        {
            return video;
        }

        var folder = cacheFolder ?? DefaultCacheFolder;
        Directory.CreateDirectory(folder);
        var file = new FileInfo(video);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{file.FullName.ToUpperInvariant()}|{file.LastWriteTimeUtc.Ticks}|{file.Length}")))[..24];
        var preview = Path.Combine(folder, key + ".mp4");
        if (File.Exists(preview))
        {
            File.SetLastWriteTimeUtc(preview, DateTime.UtcNow);
            return preview;
        }

        var tmp = preview + ".tmp.mp4";
        List<string> args = ["-v", "error", "-y", "-i", video, "-map", "0:v:0"];
        if (info.AudioTracks[0] == MixTrackName)
        {
            args.AddRange(["-map", "0:a:0", "-c", "copy"]);
        }
        else
        {
            args.AddRange(["-filter_complex", Ffmpeg.MixFilter(info.AudioTracks.Count, "[a]"), "-map", "[a]", "-c:v", "copy", "-c:a", "aac", "-b:a", "160k"]);
        }

        args.Add(tmp);
        await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath, args, ct: ct).ConfigureAwait(false);
        File.Move(tmp, preview, overwrite: true);
        Trim(folder, keep);
        return preview;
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
