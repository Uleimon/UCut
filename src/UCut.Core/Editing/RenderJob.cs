using System.Globalization;
using UCut.Settings;

namespace UCut.Editing;

/// <summary>Everything needed for the final ffmpeg run. Width/Height are the size of the OUTPUT video.</summary>
public sealed record RenderJob(
    string Input,
    string Output,
    CutPlan Cut,
    int Width,
    int Height,
    string? AssFileName,
    string? LogoPath,
    LogoSettings Logo,
    double? LogoCenterYOverride,
    ReframePlan? Reframe = null,
    bool UseCover = true,
    int AudioTracks = 1,
    AudioPlan? Audio = null,
    ReactionPlan? Reaction = null,
    IReadOnlyList<(double Start, double End)>? PunchIns = null,
    LayoutPlan? Layout = null);

/// <summary>Another layout than the recorded one (cam strip 0..CamEdge of the height). No logo or cover box with it.</summary>
public sealed record LayoutPlan(ClipLayout Layout, double CamEdge, (double X, double Y)? Face)
{
    /// <summary>Where the game picture starts (below name plate and logo). 0 = right under the cam.</summary>
    public double GameTop { get; init; }
}

/// <summary>
/// Background music and how the tracks come out. TrackNames = names of the source tracks (OBS titles).
/// </summary>
public sealed record AudioPlan(string? Music, double MusicBelowDb, bool Ducking, bool SeparateTracks, IReadOnlyList<string> TrackNames)
{
    /// <summary>Loudness of voice + game in the mix with music (LUFS). The music sits MusicBelowDb under it.</summary>
    public const double VoiceLufs = -16;

    /// <summary>Loudness of the mix without music (TikTok/Shorts level, like the story reels).</summary>
    public const double MixLufs = -14;

    internal static string Loudness => $"loudnorm=I={MixLufs.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}:TP=-1.5:LRA=11,aresample=48000,alimiter=limit=0.84:level=false";
}

public static class RenderCommand
{
    /// <summary>Builds the ffmpeg arguments. The ASS file is referenced by name only, ffmpeg runs in its folder (no path escaping trouble on Windows).</summary>
    public static List<string> Build(RenderJob job)
    {
        var ci = CultureInfo.InvariantCulture;
        var args = new List<string>
        {
            "-v", "error", "-y",
            "-ss", job.Cut.Start.ToString("0.###", ci),
            "-t", job.Cut.Duration.ToString("0.###", ci),
            "-i", job.Input,
        };

        var useLogo = job.Logo.Enabled && job.LogoPath is not null && job.Layout is not { Layout: not ClipLayout.Standard };
        if (useLogo)
        {
            args.AddRange(["-i", job.LogoPath!]);
        }

        var filters = new List<string>();
        var current = "[0:v]";
        var step = 0;
        string Next() => $"[v{++step}]";

        if (job.Reframe is { } reframe)
        {
            var n = Next();
            filters.Add(reframe.Filter(current, n));
            current = n;
        }

        // Reaction zoom needs the clean picture (without logo/cover) as its source.
        string? camSource = null;
        if (job.Reaction is not null)
        {
            filters.Add($"{current}split=2[vsrc][vcamsrc]");
            current = "[vsrc]";
            camSource = "[vcamsrc]";
        }

        // Another layout (only cam, only game, cam in the corner).
        if (job.Layout is { } lp && ClipLayouts.Filter(lp.Layout, current, "[vlay]", job.Width, job.Height, lp.CamEdge, lp.Face, lp.GameTop) is { } layoutFilter)
        {
            filters.Add(layoutFilter);
            current = "[vlay]";
        }

        // Jump zoom: at the laughs the picture jumps 10 % closer for a moment (classic shorts cut).
        if (job.PunchIns is { Count: > 0 } punchIns)
        {
            var ci2 = CultureInfo.InvariantCulture;
            var when = string.Join('+', punchIns.Select(p => $"between(t,{p.Start.ToString("0.###", ci2)},{p.End.ToString("0.###", ci2)})"));
            var zw = Even(job.Width * 1.1);
            var zh = Even(job.Height * 1.1);
            var n = Next();
            filters.Add($"{current}split=2[pa][pb];[pb]scale={zw}:{zh},crop={job.Width}:{job.Height},setsar=1[pz];[pa]scale={job.Width}:{job.Height},setsar=1[pn];[pn][pz]overlay=0:0:enable='{when}'{n}");
            current = n;
        }

        // The cover box belongs to Ulei's vertical layout; reframed clips and clips with another layout have no name plate there.
        if (useLogo && job.UseCover && job.Reframe is null && job.Logo.Cover is { } cover)
        {
            var n = Next();
            filters.Add($"{current}drawbox=x={Px(cover.X, job.Width)}:y={Px(cover.Y, job.Height)}:w={Px(cover.Width, job.Width)}:h={Px(cover.Height, job.Height)}:color=0x{cover.Color.TrimStart('#')}:t=fill{n}");
            current = n;
        }

        if (useLogo)
        {
            var logoWidth = Even(job.Logo.WidthFraction * job.Width);
            var cx = Px(job.Logo.CenterX ?? 0.5, job.Width);
            var cy = Px(job.LogoCenterYOverride ?? job.Logo.CenterY ?? 0.33, job.Height);
            filters.Add($"[1:v]scale={logoWidth}:-1[logo]");
            var n = Next();
            filters.Add($"{current}[logo]overlay=x={cx}-w/2:y={cy}-h/2{n}");
            current = n;
        }

        if (job.Reaction is { } reaction)
        {
            var n = Next();
            filters.Add(reaction.Filter(camSource!, current, n, job.Width, job.Height));
            current = n;
        }

        if (job.AssFileName is not null)
        {
            var n = Next();
            filters.Add($"{current}ass={job.AssFileName}{n}");
            current = n;
        }

        var video = current == "[0:v]" ? "0:v" : current;
        var audio = AudioGraph(job, musicInput: useLogo ? 2 : 1, filters, args);
        if (filters.Count > 0 || audio.Maps.Count > 0)
        {
            if (filters.Count > 0)
            {
                args.AddRange(["-filter_complex", string.Join(';', filters)]);
            }

            args.AddRange(["-map", video]);
            if (audio.Maps.Count == 0)
            {
                args.AddRange(["-map", "0:a?"]);
            }

            foreach (var map in audio.Maps)
            {
                args.AddRange(["-map", map]);
            }

            args.AddRange(audio.Metadata);
        }

        args.AddRange(["-c:v", "libx264", "-preset", "medium", "-crf", "20", "-threads", UCut.Media.Gentle.EncoderThreads, "-pix_fmt", "yuv420p",
                       "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart", job.Output]);
        return args;
    }

    private sealed record AudioOut(List<string> Maps, List<string> Metadata);

    /// <summary>
    /// Builds the audio part. Track 1 is always everything mixed (players and TikTok play only track 1).
    /// With separate tracks the own tracks and the music follow as extra tracks (for Premiere).
    /// Adds the music input to <paramref name="args"/> (must come right after the other inputs).
    /// </summary>
    private static AudioOut AudioGraph(RenderJob job, int musicInput, List<string> filters, List<string> args)
    {
        var ci = CultureInfo.InvariantCulture;
        var n = job.AudioTracks;
        var plan = job.Audio;
        var music = plan?.Music is { Length: > 0 } m && File.Exists(m) ? m : null;
        var separate = plan is { SeparateTracks: true } && n > 0 && (n > 1 || music is not null);
        var maps = new List<string>();
        var meta = new List<string>();

        if (music is null)
        {
            if (n == 0)
            {
                return new AudioOut(maps, meta);
            }

            // OBS records quietly (Ulei's clips came out at -22 to -30 LUFS and sounded silent on the tablet),
            // so the mix is brought to TikTok loudness. The separate tracks for Premiere stay untouched.
            filters.Add(n > 1 ? UCut.Media.Ffmpeg.MixFilter(n, "[mixraw]") : "[0:a:0]anull[mixraw]");
            filters.Add($"[mixraw]{AudioPlan.Loudness}[aout]");
        }
        else
        {
            var d = job.Cut.Duration;
            args.AddRange(["-stream_loop", "-1", "-t", d.ToString("0.###", ci), "-i", music]);
            var musicLufs = AudioPlan.VoiceLufs - plan!.MusicBelowDb;
            var fadeOut = Math.Min(2, d / 4);
            filters.Add($"[{musicInput}:a]aresample=48000,loudnorm=I={musicLufs.ToString("0.#", ci)}:TP=-3:LRA=11,aresample=48000," +
                        $"afade=t=in:d={Math.Min(1, d / 4).ToString("0.###", ci)},afade=t=out:st={(d - fadeOut).ToString("0.###", ci)}:d={fadeOut.ToString("0.###", ci)}[mus]");
            var musicOut = "[mus]";
            if (n == 0)
            {
                filters.Add("[mus]anull[aout]");
            }
            else
            {
                filters.Add(n > 1 ? UCut.Media.Ffmpeg.MixFilter(n, "[voice]") : "[0:a:0]anull[voice]");
                filters.Add($"[voice]loudnorm=I={AudioPlan.VoiceLufs.ToString("0.#", ci)}:TP=-1.5:LRA=11,aresample=48000[vn]");
                var voice = "[vn]";
                if (plan.Ducking)
                {
                    // music ducks while someone talks
                    filters.Add("[vn]asplit=2[vmain][vkey]");
                    filters.Add("[mus][vkey]sidechaincompress=threshold=0.03:ratio=4:attack=30:release=600[mduck]");
                    voice = "[vmain]";
                    musicOut = "[mduck]";
                }

                if (separate)
                {
                    filters.Add($"{musicOut}asplit=2[mmix][mtrack]");
                    musicOut = "[mmix]";
                }

                filters.Add($"{voice}{musicOut}amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95[aout]");
            }
        }

        maps.Add("[aout]");
        if (separate)
        {
            meta.AddRange(["-metadata:s:a:0", "title=Mix (alles)", "-metadata:s:a:0", "handler_name=Mix (alles)", "-disposition:a:0", "default"]);
            for (var i = 0; i < n; i++)
            {
                maps.Add($"0:a:{i}");
                var name = plan!.TrackNames.Count > i ? plan.TrackNames[i] : $"Audio {i + 1}";
                meta.AddRange([$"-metadata:s:a:{maps.Count - 1}", $"title={name}", $"-metadata:s:a:{maps.Count - 1}", $"handler_name={name}", $"-disposition:a:{maps.Count - 1}", "0"]);
            }

            if (music is not null)
            {
                maps.Add("[mtrack]");
                meta.AddRange([$"-metadata:s:a:{maps.Count - 1}", "title=Musik", $"-metadata:s:a:{maps.Count - 1}", "handler_name=Musik", $"-disposition:a:{maps.Count - 1}", "0"]);
            }
        }

        return new AudioOut(maps, meta);
    }

    private static int Px(double fraction, int size) => (int)Math.Round(fraction * size);

    private static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
}
