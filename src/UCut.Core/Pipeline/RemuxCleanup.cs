using UCut.Media;

namespace UCut.Pipeline;

/// <summary>
/// OBS remux leaves every clip twice (MKV + MP4). With the setting on, the MKV goes to the recycle bin once the MP4 is
/// complete and has the same length and the same sound tracks, so nothing is lost and it can be brought back from there.
/// </summary>
public static class RemuxCleanup
{
    /// <summary>Moves a file to the recycle bin. Tests replace it.</summary>
    internal static Action<string> Recycle { get; set; } = path =>
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Papierkorb gibt es nur unter Windows.");
        }

        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    };

    /// <summary>True when the MKV was moved to the recycle bin.</summary>
    public static async Task<bool> RecycleIfSameAsync(string mkv, Ffmpeg ffmpeg, Action<string> log, CancellationToken ct)
    {
        var mp4 = Path.ChangeExtension(mkv, ".mp4");
        if (string.Equals(Path.GetExtension(mkv), ".mp4", StringComparison.OrdinalIgnoreCase) || !File.Exists(mkv) || !File.Exists(mp4))
        {
            return false;
        }

        if (!await ClipWatcher.WaitUntilCompleteAsync(mp4, TimeSpan.FromSeconds(3), ct, TimeSpan.FromMinutes(10)).ConfigureAwait(false)
            || !await ClipWatcher.WaitUntilCompleteAsync(mkv, TimeSpan.FromSeconds(1), ct, TimeSpan.FromMinutes(2)).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            var a = await ffmpeg.ProbeAsync(mkv, ct).ConfigureAwait(false);
            var b = await ffmpeg.ProbeAsync(mp4, ct).ConfigureAwait(false);
            if (Math.Abs(a.DurationSeconds - b.DurationSeconds) > 0.5 || a.AudioTracks.Count != b.AudioTracks.Count)
            {
                log($"{Path.GetFileName(mkv)} bleibt: die MP4 daneben ist anders (Länge oder Tonspuren).");
                return false;
            }

            Recycle(mkv);
            log($"{Path.GetFileName(mkv)} in den Papierkorb gelegt (die MP4 daneben ist gleich).");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or PlatformNotSupportedException)
        {
            log($"{Path.GetFileName(mkv)} konnte nicht in den Papierkorb: {ex.Message}");
            return false;
        }
    }

    /// <summary>MKV/MOV files in the folder that have an MP4 next to them (the doubles from before).</summary>
    public static List<string> Doubles(string folder) =>
        !Directory.Exists(folder) ? [] :
        Directory.EnumerateFiles(folder).Where(f => !f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && ClipImport.IsVideo(f) && ClipImport.HasMp4Twin(f)).ToList();
}
