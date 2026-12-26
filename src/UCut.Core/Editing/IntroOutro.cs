using System.Globalization;

namespace UCut.Editing;

/// <summary>One piece put before or after the clip: a video, or a picture shown for <see cref="PictureSeconds"/>.</summary>
public sealed record ClipPart(string Path, bool IsPicture, bool HasAudio, double Seconds);

/// <summary>Puts an intro and/or outro around the finished clip (second ffmpeg run).</summary>
public static class IntroOutro
{
    public const double PictureSeconds = 1.5;

    private static readonly HashSet<string> PictureTypes = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".webp" };

    public static bool IsPicture(string path) => PictureTypes.Contains(System.IO.Path.GetExtension(path));

    /// <summary>
    /// ffmpeg arguments: intro + clip + outro, each scaled into the clip size (black bars if the shape differs), same frame rate.
    /// Every audio track of the clip continues through intro/outro: the intro sound on track 1 (the mix), silence on the others.
    /// </summary>
    public static List<string> Build(string clip, int width, int height, double fps, int audioTracks, ClipPart? intro, ClipPart? outro, string output)
    {
        var ci = CultureInfo.InvariantCulture;
        var parts = new List<ClipPart?> { intro, null, outro }.Where((p, i) => i == 1 || p is not null).ToList();
        var args = new List<string> { "-v", "error", "-y" };
        foreach (var p in parts)
        {
            if (p is null)
            {
                args.AddRange(["-i", clip]);
            }
            else if (p.IsPicture)
            {
                args.AddRange(["-loop", "1", "-framerate", fps.ToString("0.###", ci), "-t", p.Seconds.ToString("0.###", ci), "-i", p.Path]);
            }
            else
            {
                args.AddRange(["-i", p.Path]);
            }
        }

        var rate = fps.ToString("0.###", ci);
        var filters = new List<string>();
        var concatInputs = new System.Text.StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            filters.Add($"[{i}:v]scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={rate},format=yuv420p[cv{i}]");
            concatInputs.Append(CultureInfo.InvariantCulture, $"[cv{i}]");
            for (var a = 0; a < audioTracks; a++)
            {
                if (p is null)
                {
                    filters.Add($"[{i}:a:{a}]aresample=48000,aformat=channel_layouts=stereo[ca{i}_{a}]");
                }
                else if (a == 0 && p.HasAudio)
                {
                    filters.Add($"[{i}:a:0]aresample=48000,aformat=channel_layouts=stereo,apad,atrim=0:{p.Seconds.ToString("0.###", ci)}[ca{i}_{a}]");
                }
                else
                {
                    filters.Add($"anullsrc=r=48000:cl=stereo,atrim=0:{p.Seconds.ToString("0.###", ci)}[ca{i}_{a}]");
                }

                concatInputs.Append(CultureInfo.InvariantCulture, $"[ca{i}_{a}]");
            }
        }

        var outs = "[vout]" + string.Concat(Enumerable.Range(0, audioTracks).Select(a => $"[aout{a}]"));
        filters.Add($"{concatInputs}concat=n={parts.Count}:v=1:a={audioTracks}{outs}");
        args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "[vout]"]);
        for (var a = 0; a < audioTracks; a++)
        {
            args.AddRange(["-map", $"[aout{a}]"]);
        }

        // keep the track names and which track plays first
        args.AddRange(["-map_metadata", parts.IndexOf(null).ToString(ci)]);
        for (var a = 0; a < audioTracks; a++)
        {
            args.AddRange([$"-map_metadata:s:a:{a}", $"{parts.IndexOf(null)}:s:a:{a}", $"-disposition:a:{a}", a == 0 ? "default" : "0"]);
        }

        args.AddRange(["-c:v", "libx264", "-preset", "medium", "-crf", "20", "-threads", UCut.Media.Gentle.EncoderThreads, "-pix_fmt", "yuv420p",
                       "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart", output]);
        return args;
    }
}
