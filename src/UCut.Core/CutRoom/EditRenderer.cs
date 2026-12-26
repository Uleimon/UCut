using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace UCut.CutRoom;

public enum ExportFormat
{
    /// <summary>Video with H.264 and AAC sound, plays everywhere (TikTok, YouTube, Instagram).</summary>
    Mp4H264,

    /// <summary>Only the sound as MP3.</summary>
    Mp3,
}

public enum ExportSize
{
    Original,
    Vertical1080,
    Vertical720,
    Landscape1080,
}

public enum ExportQuality
{
    High,
    Medium,
    Small,
}

public sealed record ExportOptions(ExportFormat Format = ExportFormat.Mp4H264, ExportSize Size = ExportSize.Original,
                                   ExportQuality Quality = ExportQuality.High, int AudioKbps = 192, string TextFont = "Arial")
{
    public string Extension => Format == ExportFormat.Mp3 ? ".mp3" : ".mp4";
}

/// <summary>Builds and runs the ffmpeg command that renders an <see cref="EditProject"/>.</summary>
public static class EditRenderer
{
    /// <summary>Name of the text-effects subtitle file, written next to the render (working directory).</summary>
    public const string EffectsAssName = "ucut-effekte.ass";

    public static List<string> BuildArguments(EditProject p, ExportOptions o, string output, bool withTextFile = false)
    {
        if (p.Segments.Count == 0 || p.Duration <= 0)
        {
            throw new InvalidOperationException("Im Schnitt ist nichts mehr übrig.");
        }

        var ci = CultureInfo.InvariantCulture;
        string F(double v) => v.ToString("0.###", ci);
        var args = new List<string> { "-hide_banner", "-y", "-i", p.Source };
        var music = p.Music is { Muted: false, Volume: > 0 } m && File.Exists(m.Path) ? m : null;
        if (music is not null)
        {
            if (music.Loop)
            {
                args.AddRange(["-stream_loop", "-1"]);
            }

            args.AddRange(["-i", music.Path]);
        }

        var firstEffectInput = music is null ? 1 : 2;
        var effects = p.Effects.Where(e => e.Duration > 0 && e.Start < p.Duration).ToList();
        args.AddRange(EffectFilters.Inputs(effects));

        var n = p.Segments.Count;
        var g = new StringBuilder();
        var video = o.Format == ExportFormat.Mp4H264;
        var total = p.Duration;

        if (video)
        {
            for (var i = 0; i < n; i++)
            {
                var seg = p.Segments[i];
                var trim = $"[0:v]trim=start={F(seg.In)}:end={F(seg.Out)},setpts=PTS-STARTPTS";
                g.Append(seg.Animated ? KeyframeFilter(trim, seg, p.Width, p.Height, p.FrameRate, i)
                    : seg.HasTransform ? TransformFilter(trim, seg, p.Width, p.Height, i) : $"{trim}[v{i}];");
            }

            for (var i = 0; i < n; i++)
            {
                g.Append(ci, $"[v{i}]");
            }

            g.Append(ci, $"concat=n={n}:v=1:a=0,{SizeFilter(o.Size, p.Width, p.Height)}");
            if (p.FadeIn > 0)
            {
                g.Append(ci, $",fade=t=in:st=0:d={F(p.FadeIn)}");
            }

            if (p.FadeOut > 0)
            {
                g.Append(ci, $",fade=t=out:st={F(Math.Max(0, total - p.FadeOut))}:d={F(p.FadeOut)}");
            }

            if (effects.Count > 0)
            {
                var (w, h) = OutputSize(o.Size, p.Width, p.Height);
                g.Append("[vbase];");
                g.Append(EffectFilters.Video(effects, firstEffectInput, w, h, "[vbase]", "[vfx]", withTextFile ? EffectsAssName : null));
                g.Append("[vfx]format=yuv420p[vout];");
            }
            else
            {
                g.Append(",format=yuv420p[vout];");
            }
        }

        var mixInputs = new List<string>();
        for (var k = 0; k < p.Tracks.Count; k++)
        {
            var t = p.Tracks[k];
            if (t.Muted || t.Volume <= 0)
            {
                continue;
            }

            for (var i = 0; i < n; i++)
            {
                g.Append(ci, $"[0:a:{k}]atrim=start={F(p.Segments[i].In)}:end={F(p.Segments[i].Out)},asetpts=PTS-STARTPTS[a{k}s{i}];");
            }

            for (var i = 0; i < n; i++)
            {
                g.Append(ci, $"[a{k}s{i}]");
            }

            g.Append(ci, $"concat=n={n}:v=0:a=1,volume={F(t.Volume)}[a{k}];");
            mixInputs.Add($"[a{k}]");
        }

        if (music is not null)
        {
            var delayMs = (int)Math.Round(Math.Max(0, music.StartAt) * 1000);
            var fade = music.FadeOutSeconds > 0 ? $",afade=t=out:st={F(Math.Max(0, total - music.FadeOutSeconds))}:d={F(music.FadeOutSeconds)}" : "";
            g.Append(ci, $"[1:a]aresample=48000,volume={F(music.Volume)},adelay={delayMs}:all=1,atrim=0:{F(total)}{fade}[mus];");
            mixInputs.Add("[mus]");
        }

        var (sfxGraph, sfxLabels) = EffectFilters.Audio(effects, firstEffectInput);
        g.Append(sfxGraph);
        mixInputs.AddRange(sfxLabels);

        var hasAudio = mixInputs.Count > 0;
        if (hasAudio)
        {
            g.Append(string.Concat(mixInputs));
            g.Append(mixInputs.Count == 1 ? "anull" : $"amix=inputs={mixInputs.Count}:normalize=0:duration=longest");
            g.Append(ci, $",atrim=0:{F(total)}");
            if (p.FadeIn > 0)
            {
                g.Append(ci, $",afade=t=in:st=0:d={F(p.FadeIn)}");
            }

            if (p.FadeOut > 0)
            {
                g.Append(ci, $",afade=t=out:st={F(Math.Max(0, total - p.FadeOut))}:d={F(p.FadeOut)}");
            }

            g.Append("[aout]");
        }
        else if (!video)
        {
            throw new InvalidOperationException("Für MP3 muss mindestens eine Tonspur an sein.");
        }

        args.AddRange(["-filter_complex", g.ToString().TrimEnd(';')]);
        if (video)
        {
            var (crf, preset) = o.Quality switch
            {
                ExportQuality.High => ("18", "slow"),
                ExportQuality.Medium => ("22", "medium"),
                _ => ("27", "veryfast"),
            };
            args.AddRange(["-map", "[vout]"]);
            if (hasAudio)
            {
                args.AddRange(["-map", "[aout]", "-c:a", "aac", "-b:a", $"{o.AudioKbps}k"]);
            }

            args.AddRange(["-c:v", "libx264", "-preset", preset, "-crf", crf, "-threads", UCut.Media.Gentle.EncoderThreads, "-movflags", "+faststart"]);
        }
        else
        {
            args.AddRange(["-map", "[aout]", "-vn", "-c:a", "libmp3lame", "-b:a", $"{o.AudioKbps}k"]);
        }

        args.AddRange(["-t", F(total), "-progress", "pipe:1", "-nostats", output]);
        return args;
    }

    /// <summary>
    /// Zoom, shift and rotation of one piece (like Premiere's "Bewegung"): the picture is scaled and rotated, then laid onto a
    /// black frame of the original size at the shifted spot. What moves out of the frame is cut off.
    /// </summary>
    internal static string TransformFilter(string trimmed, EditSegment seg, int width, int height, int i)
    {
        var ci = CultureInfo.InvariantCulture;
        string F(double v) => v.ToString("0.####", ci);
        var s = Math.Clamp(seg.Scale, 0.05, 10);
        var w = Math.Max(2, (int)Math.Round(width * s / 2) * 2);
        var h = Math.Max(2, (int)Math.Round(height * s / 2) * 2);
        var rot = Math.Abs(seg.Rotation) > 0.05
            ? $",rotate={F(seg.Rotation * Math.PI / 180)}:ow=rotw({F(seg.Rotation * Math.PI / 180)}):oh=roth({F(seg.Rotation * Math.PI / 180)}):c=none"
            : "";
        var x = $"(W-w)/2+{F(seg.X * width)}";
        var y = $"(H-h)/2+{F(seg.Y * height)}";
        return string.Create(ci,
            $"{trimmed},split[t{i}a][t{i}b];[t{i}a]drawbox=x=0:y=0:w=iw:h=ih:c=black:t=fill,setsar=1[t{i}bg];" +
            $"[t{i}b]scale={w}:{h},setsar=1,format=rgba{rot}[t{i}fg];[t{i}bg][t{i}fg]overlay=x='{x}':y='{y}':format=auto,format=yuv420p[v{i}];");
    }

    /// <summary>
    /// A zoom/pan/rotation that moves during the piece (keyframes): the perspective filter takes, per frame, the four corners
    /// of the picture from the right spot of the source, with sub-pixel accuracy so slow zooms do not shake.
    /// </summary>
    internal static string KeyframeFilter(string trimmed, EditSegment seg, int width, int height, double fps, int i)
    {
        var ci = CultureInfo.InvariantCulture;
        string F(double v) => v.ToString("0.#####", ci);
        fps = fps is > 1 and < 241 ? fps : 30;
        var keys = seg.Keyframes.OrderBy(k => k.Time).ToList();

        // time inside the piece = frame number / fps; keyframe times are source seconds, so shift by the piece start
        var t = $"(in/{F(fps)}+{F(seg.In)})";
        string Value(Func<TransformKey, double> get)
        {
            var expr = F(get(keys[^1]));
            for (var k = keys.Count - 2; k >= 0; k--)
            {
                var a = keys[k];
                var b = keys[k + 1];
                var u = $"clip(({t}-{F(a.Time)})/{F(Math.Max(1e-6, b.Time - a.Time))},0,1)";
                var eased = $"({u}*{u}*(3-2*{u}))";
                var seg = $"({F(get(a))}+({F(get(b) - get(a))})*{eased})";
                expr = $"if(lt({t},{F(b.Time)}),{seg},{expr})";
            }

            return $"if(lt({t},{F(keys[0].Time)}),{F(get(keys[0]))},{expr})";
        }

        var s = $"max(0.05,{Value(k => k.Scale)})";
        var tx = $"({Value(k => k.X)})*W";
        var ty = $"({Value(k => k.Y)})*H";
        var a = $"({Value(k => k.Rotation * Math.PI / 180)})";

        // source point for an output corner: undo shift, rotation and zoom around the centre
        string Corner(string ox, string oy, bool wantX)
        {
            var dx = $"({ox}-W/2-{tx})";
            var dy = $"({oy}-H/2-{ty})";
            return wantX ? $"W/2+(cos({a})*{dx}+sin({a})*{dy})/{s}" : $"H/2+(-sin({a})*{dx}+cos({a})*{dy})/{s}";
        }

        var corners = new[] { ("0", "0"), ("W", "0"), ("0", "H"), ("W", "H") };
        var opts = string.Join(':', corners.SelectMany((c, n) => new[]
        {
            $"x{n}='{Corner(c.Item1, c.Item2, true)}'",
            $"y{n}='{Corner(c.Item1, c.Item2, false)}'",
        }));
        return string.Create(ci, $"{trimmed},fps={F(fps)},perspective={opts}:interpolation=cubic:sense=source:eval=frame,setsar=1[v{i}];");
    }

    public static (int Width, int Height) OutputSize(ExportSize size, int srcW, int srcH) => size switch
    {
        ExportSize.Vertical1080 => (1080, 1920),
        ExportSize.Vertical720 => (720, 1280),
        ExportSize.Landscape1080 => (1920, 1080),
        _ => (srcW - (srcW % 2), srcH - (srcH % 2)),
    };

    internal static string SizeFilter(ExportSize size, int srcW, int srcH)
    {
        var (w, h) = OutputSize(size, srcW, srcH);
        return size == ExportSize.Original
            ? $"scale={w}:{h},setsar=1"
            : $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:black,setsar=1";
    }

    /// <summary>Renders and reports progress 0..1 (from ffmpeg's -progress output).</summary>
    public static async Task RenderAsync(string ffmpegPath, EditProject project, ExportOptions options, string output,
                                         IProgress<double>? progress = null, CancellationToken ct = default)
    {
        // Text effects go through an ASS file; ffmpeg finds it by name in the working folder (no path escaping on Windows).
        var work = Directory.CreateTempSubdirectory("ucut-export-");
        var (w, h) = OutputSize(options.Size, project.Width, project.Height);
        var ass = options.Format == ExportFormat.Mp4H264 ? EffectFilters.TextAss(project.Effects, w, h, options.TextFont) : null;
        if (ass is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(work.FullName, EffectsAssName), UCut.Captions.TextFit.Clean(ass), ct).ConfigureAwait(false);
        }

        try
        {
            await RunAsync(ffmpegPath, BuildArguments(project, options, Path.GetFullPath(output), ass is not null), work.FullName, project.Duration, output, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            try { work.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static async Task RunAsync(string ffmpegPath, List<string> args, string workDir, double total, string output, IProgress<double>? progress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            UCut.Media.Gentle.Lower(proc);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"'{ffmpegPath}' konnte nicht gestartet werden. Ist ffmpeg installiert?", ex);
        }

        var stderr = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && total > 0)
                {
                    progress?.Report(Math.Clamp(us / 1e6 / total, 0, 1));
                }
            }

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            TryDelete(output);
            throw;
        }

        if (proc.ExitCode != 0)
        {
            var err = await stderr.ConfigureAwait(false);
            TryDelete(output);
            throw new InvalidOperationException($"Export fehlgeschlagen (ffmpeg {proc.ExitCode}):\n{(err.Length > 1500 ? err[^1500..] : err)}");
        }

        progress?.Report(1);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
