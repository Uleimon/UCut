using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UCut.Media;

namespace UCut.Reels;

/// <summary>Everything the reel needs, already in reel time (except <see cref="Pieces"/>, which map source to reel).</summary>
public sealed record ReelEdit(
    IReadOnlyList<ReelPiece> Pieces,
    IReadOnlyList<(double Start, double End, bool Shake)> Punch,
    IReadOnlyList<(double Start, double End)> SlowZoom,
    IReadOnlyList<(string Kind, double Time)> Sfx,
    ReplaceGameplay? Replace)
{
    /// <summary>Own sound effects on (pop, whoosh, planned ones, end accent). Off: no effect sounds at all.</summary>
    public bool Sounds { get; init; } = true;

    public double Seconds => Pieces.Count == 0 ? 0 : Pieces[^1].ReelEnd;
}

/// <summary>Measured values of the finished reel (Ulei's checks).</summary>
public sealed record ReelCheck(double Lufs, double TruePeak, int Width, int Height, double Fps, double Seconds)
{
    public bool LoudnessOk => Math.Abs(Lufs + 14) <= 0.5 && TruePeak <= -1.0;
}

/// <summary>
/// Renders a story reel in three steps: (1) the kept pieces joined (with replaced gameplay), (2) punch-ins, shake, slow zoom,
/// text, sound effects and the end card, (3) loudness to -14 LUFS / -1 dB true peak (two-pass loudnorm, picture copied).
/// </summary>
public static partial class ReelRenderer
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    private static string F(double v) => v.ToString("0.####", Ci);

    /// <summary>Ulei's Backtrack layout: facecam on top (y 0-756), overlay band (756-990), gameplay below.</summary>
    public const int CamHeight = 756;
    public const int GameTop = 990;

    /// <summary>
    /// Step 1, one piece: cut from the source (all sound tracks mixed into one). With <paramref name="brollStart"/> the gameplay
    /// below the overlay band is replaced by footage from that time on. Each piece is its own short ffmpeg run, so memory stays small.
    /// </summary>
    public static List<string> PieceArgs(string source, int audioTracks, ReelPiece piece, double? brollStart, int width, int height, string output)
    {
        var args = new List<string> { "-v", "error", "-y", "-ss", F(piece.In), "-t", F(piece.Seconds), "-i", source };
        var g = new StringBuilder();
        if (brollStart is { } b)
        {
            args.AddRange(["-ss", F(b), "-t", F(piece.Seconds), "-i", source]);
            g.Append(Ci, $"[1:v]crop={width}:{height - GameTop}:0:{GameTop},setpts=PTS-STARTPTS[b];[0:v]setpts=PTS-STARTPTS[m];[m][b]overlay=0:{GameTop}:eof_action=pass,setsar=1[v];");
        }
        else
        {
            g.Append("[0:v]setpts=PTS-STARTPTS,setsar=1[v];");
        }

        if (audioTracks == 0)
        {
            g.Append(Ci, $"anullsrc=r=48000:cl=stereo,atrim=0:{F(piece.Seconds)}[a]");
        }
        else
        {
            g.Append(string.Concat(Enumerable.Range(0, audioTracks).Select(k => $"[0:a:{k}]aresample=48000,aformat=channel_layouts=stereo[t{k}];")));
            g.Append(string.Concat(Enumerable.Range(0, audioTracks).Select(k => $"[t{k}]")));
            g.Append(audioTracks > 1 ? $"amix=inputs={audioTracks}:normalize=0:duration=longest[a]" : "anull[a]");
        }

        args.AddRange(["-filter_complex", g.ToString(), "-map", "[v]", "-map", "[a]", "-t", F(piece.Seconds),
                       "-c:v", "libx264", "-preset", "veryfast", "-crf", "14", "-threads", Gentle.EncoderThreads, "-c:a", "pcm_s16le", output]);
        return args;
    }

    /// <summary>Piece edges on whole frames, so picture and sound stay together when the pieces are joined.</summary>
    public static List<ReelPiece> OnFrames(IReadOnlyList<ReelPiece> pieces, double fps)
    {
        var result = new List<ReelPiece>();
        var reel = 0.0;
        foreach (var p in pieces)
        {
            var a = Math.Round(p.In * fps) / fps;
            var b = Math.Round(p.Out * fps) / fps;
            if (b - a < 1 / fps)
            {
                continue;
            }

            result.Add(new ReelPiece(a, b, reel));
            reel += b - a;
        }

        return result;
    }

    /// <summary>Own sound effects, made from tones and noise (no downloaded material).</summary>
    internal static string SfxSource(string kind) => kind switch
    {
        "pop" => "aevalsrc=exprs='0.6*sin(2*PI*(700+900*t)*t)*exp(-28*t)':s=48000:d=0.18",
        "whoosh" => "anoisesrc=d=0.45:c=pink:a=0.5,bandpass=f=1600:w=1400,afade=t=in:d=0.3,afade=t=out:st=0.3:d=0.15",
        "womp" => "aevalsrc=exprs='0.55*sin(2*PI*(260*t-70*t*t))*(0.6+0.4*sin(2*PI*7*t))':s=48000:d=1.1,afade=t=out:st=0.7:d=0.4",
        "riser" => "aevalsrc=exprs='0.25*sin(2*PI*(180*t+260*t*t))+0.05*(random(0)-0.5)':s=48000:d=1.4,afade=t=in:d=1.2,highpass=f=120",
        "boom" => "aevalsrc=exprs='0.95*sin(2*PI*(70-25*t)*t)*exp(-3.5*t)':s=48000:d=1.3,lowpass=f=400",
        "accent" => "aevalsrc=exprs='0.35*sin(2*PI*880*t)*exp(-3*t)+0.25*sin(2*PI*1320*t)*exp(-3*t)+0.15*sin(2*PI*1760*t)*exp(-4*t)':s=48000:d=1.4",
        _ => "anullsrc=r=48000:cl=mono,atrim=0:0.1",
    };

    /// <summary>How long a sound effect is; the riser ends at its time, the others start there.</summary>
    internal static double SfxLength(string kind) => kind switch
    {
        "riser" => 1.4,
        "whoosh" => 0.45,
        _ => 0,
    };

    /// <summary>The automatic effects (pop at the start, whoosh before each punch-in, accent on the end card) plus the planned ones.</summary>
    public static List<(string Kind, double Start)> AllSfx(ReelEdit edit)
    {
        if (!edit.Sounds)
        {
            return [];
        }

        var list = new List<(string Kind, double Start)> { ("pop", 0) };
        list.AddRange(edit.Punch.Select(p => ("whoosh", Math.Max(0, p.Start - SfxLength("whoosh") + 0.05))));
        foreach (var (kind, time) in edit.Sfx)
        {
            var k = kind == "riser_to" ? "riser" : kind;
            list.Add((k, Math.Max(0, time - SfxLength(k))));
        }

        list.Add(("accent", edit.Seconds));
        return list;
    }

    /// <summary>Zoom factor over time: up to 1.15 during each slow zoom (smooth), 1 elsewhere.</summary>
    internal static string ZoomExpr(IReadOnlyList<(double Start, double End)> zooms)
    {
        if (zooms.Count == 0)
        {
            return "1";
        }

        var parts = zooms.Select(z =>
        {
            var u = $"clip((T-{F(z.Start)})/{F(Math.Max(0.1, z.End - z.Start))},0,1)";
            return $"between(T,{F(z.Start)},{F(z.End)})*0.15*{u}*{u}*(3-2*{u})";
        });
        return "(1+" + string.Join('+', parts) + ")";
    }

    /// <summary>Step 2: effects, text, sound effects and end card on the joined video.</summary>
    public static List<string> EffectsArgs(string condensed, ReelEdit edit, string assFile, int width, int height, double fps, string output)
    {
        var g = new StringBuilder();
        var len = edit.Seconds;
        var rate = F(Math.Clamp(fps, 24, 60));
        g.Append(Ci, $"[0:v]fps={rate},setsar=1");

        // slow zoom towards the facecam (centre at a third of the height)
        if (edit.SlowZoom.Count > 0)
        {
            var z = ZoomExpr(edit.SlowZoom).Replace("T", $"(in/{rate})", StringComparison.Ordinal);
            var cx = "W/2";
            var cy = "H*0.3";
            var opts = string.Join(':', new[] { ("0", "0"), ("W", "0"), ("0", "H"), ("W", "H") }.SelectMany((c, n) => new[]
            {
                $"x{n}='{cx}+({c.Item1}-{cx})/{z}'",
                $"y{n}='{cy}+({c.Item2}-{cy})/{z}'",
            }));
            g.Append(Ci, $",perspective={opts}:interpolation=linear:sense=source:eval=frame");
        }

        // full-screen facecam punch-ins (9:16 cut from the middle of the cam), with shake on scare / loud laugh
        if (edit.Punch.Count > 0)
        {
            var cw = (int)Math.Round(CamHeight * width / (double)height / 2) * 2;
            var on = string.Join('+', edit.Punch.Select(p => $"between(t,{F(p.Start)},{F(p.End)})"));
            var shaking = edit.Punch.Where(p => p.Shake).Select(p => $"between(t,{F(p.Start)},{F(p.End)})").ToList();
            var shake = shaking.Count == 0 ? "0" : $"({string.Join('+', shaking)})";
            var x = $"{(width - cw) / 2}+{shake}*14*sin(t*53)";
            var y = $"14+{shake}*12*sin(t*41)";
            g.Append(Ci, $"[base];[base]split[b1][b2];[b2]crop=w={cw}:h={CamHeight - 28}:x='{x}':y='{y}',scale={width}:{height},setsar=1[cam];");
            g.Append(Ci, $"[b1][cam]overlay=0:0:enable='{on}'");
        }

        g.Append(Ci, $"[story];color=c=0x0D0E12:s={width}x{height}:r={rate}:d={F(ReelAss.EndCardSeconds)},setsar=1[card];[story][card]concat=n=2:v=1:a=0,ass={assFile},format=yuv420p[vout];");

        // sound: the story, silence under the end card, the effects
        var sfx = AllSfx(edit);
        g.Append(Ci, $"[0:a]aresample=48000,aformat=channel_layouts=stereo,apad=whole_dur={F(len + ReelAss.EndCardSeconds)}[voice];");
        for (var i = 0; i < sfx.Count; i++)
        {
            var ms = (int)Math.Round(sfx[i].Start * 1000);
            var vol = sfx[i].Kind is "boom" ? 0.9 : sfx[i].Kind is "whoosh" ? 0.45 : 0.6;
            g.Append(Ci, $"{SfxSource(sfx[i].Kind)},aresample=48000,aformat=channel_layouts=stereo,volume={F(vol)},adelay={ms}:all=1[s{i}];");
        }

        g.Append("[voice]");
        g.Append(string.Concat(Enumerable.Range(0, sfx.Count).Select(i => $"[s{i}]")));
        g.Append(sfx.Count == 0 ? "anull," : $"amix=inputs={sfx.Count + 1}:normalize=0:duration=first,");
        g.Append(Ci, $"atrim=0:{F(len + ReelAss.EndCardSeconds)}[aout]");
        return ["-v", "error", "-y", "-i", condensed, "-filter_complex", g.ToString(), "-map", "[vout]", "-map", "[aout]",
                "-c:v", "libx264", "-preset", "medium", "-crf", "18", "-threads", Gentle.EncoderThreads, "-pix_fmt", "yuv420p",
                "-c:a", "pcm_s16le", output];
    }

    /// <summary>Step 3a: loudnorm measurement (first pass).</summary>
    public static List<string> MeasureArgs(string file) =>
        ["-hide_banner", "-nostats", "-i", file, "-map", "0:a", "-af", "loudnorm=I=-14:TP=-1.5:LRA=11:print_format=json", "-f", "null", "-"];

    /// <summary>Step 3b: the measured values applied linearly; the picture is only copied.</summary>
    public static List<string> NormalizeArgs(string file, JsonElement m, string output)
    {
        string V(string name) => m.GetProperty(name).GetString() ?? "0";
        var af = $"loudnorm=I=-14:TP=-1.5:LRA=11:measured_I={V("input_i")}:measured_TP={V("input_tp")}:measured_LRA={V("input_lra")}:measured_thresh={V("input_thresh")}:offset={V("target_offset")}:linear=true,aresample=48000,alimiter=limit=0.84:level=false"; // true peak stays under -1 dB
        return ["-v", "error", "-y", "-i", file, "-map", "0:v", "-map", "0:a", "-c:v", "copy", "-af", af, "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output];
    }

    /// <summary>The JSON block loudnorm prints at the end of its output.</summary>
    public static JsonElement ParseLoudnorm(string stderr)
    {
        var start = stderr.LastIndexOf('{');
        var end = stderr.LastIndexOf('}');
        if (start < 0 || end < start)
        {
            throw new InvalidDataException("Lautheit konnte nicht gemessen werden.");
        }

        using var doc = JsonDocument.Parse(stderr[start..(end + 1)]);
        return doc.RootElement.Clone();
    }

    /// <summary>Integrated loudness and true peak from ebur128 (ffmpeg -af ebur128=peak=true).</summary>
    public static (double Lufs, double TruePeak) ParseEbur128Summary(string stderr)
    {
        var summary = stderr[Math.Max(0, stderr.LastIndexOf("Summary:", StringComparison.Ordinal))..];
        var i = IntegratedLine().Match(summary);
        var p = PeakLine().Match(summary);
        return (i.Success ? double.Parse(i.Groups[1].Value, Ci) : double.NaN, p.Success ? double.Parse(p.Groups[1].Value, Ci) : double.NaN);
    }

    [GeneratedRegex(@"I:\s+(-?[0-9.]+) LUFS")]
    private static partial Regex IntegratedLine();

    [GeneratedRegex(@"Peak:\s+(-?[0-9.]+|-inf) dBFS")]
    private static partial Regex PeakLine();
}
