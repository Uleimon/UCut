using System.Text.Json;
using UCut.Media;
using UCut.Settings;

namespace UCut.CutRoom;

/// <summary>Zoom, position and rotation (Premiere's "Bewegung").</summary>
public interface ITransform
{
    double Scale { get; set; }
    double X { get; set; }
    double Y { get; set; }
    double Rotation { get; set; }
}

/// <summary>Transform at one moment of a piece (like a Premiere keyframe). Time = source seconds, so splitting keeps it in place.</summary>
public sealed class TransformKey : ITransform
{
    public double Time { get; set; }
    public double Scale { get; set; } = 1.0;
    public double X { get; set; }
    public double Y { get; set; }
    public double Rotation { get; set; }
}

/// <summary>A transform value at one moment (the result of interpolating keyframes).</summary>
public readonly record struct TransformState(double Scale, double X, double Y, double Rotation)
{
    public static readonly TransformState Identity = new(1, 0, 0, 0);

    public bool IsIdentity => Math.Abs(Scale - 1) <= 0.001 && Math.Abs(X) <= 0.0005 && Math.Abs(Y) <= 0.0005 && Math.Abs(Rotation) <= 0.05;
}

/// <summary>A piece of the source video that stays in the cut (source times in seconds).</summary>
public sealed class EditSegment : ITransform
{
    public double In { get; set; }
    public double Out { get; set; }
    public double Duration => Math.Max(0, Out - In);

    /// <summary>Zoom like Premiere's "Skalierung": 1 = as recorded, 2 = twice as big.</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>Shift of the picture as a part of the frame width/height (0 = centred, 0.5 = half a frame to the right/down).</summary>
    public double X { get; set; }

    public double Y { get; set; }

    /// <summary>Rotation in degrees, clockwise.</summary>
    public double Rotation { get; set; }

    /// <summary>Keyframes (source time order). When there are any, they decide the transform and the fixed values above are not used.</summary>
    public List<TransformKey> Keyframes { get; set; } = [];

    public bool Animated => Keyframes.Count > 0;

    public bool HasTransform => Animated || !new TransformState(Scale, X, Y, Rotation).IsIdentity;

    /// <summary>Transform at a source time: the fixed values, or the keyframes smoothly blended (ease in/out like Premiere's "Bezier").</summary>
    public TransformState TransformAt(double sourceTime)
    {
        if (Keyframes.Count == 0)
        {
            return new TransformState(Scale, X, Y, Rotation);
        }

        var k = Keyframes.OrderBy(x => x.Time).ToList();
        if (sourceTime <= k[0].Time)
        {
            return State(k[0]);
        }

        for (var i = 0; i < k.Count - 1; i++)
        {
            if (sourceTime < k[i + 1].Time)
            {
                var u = Ease((sourceTime - k[i].Time) / Math.Max(1e-6, k[i + 1].Time - k[i].Time));
                return new TransformState(
                    Lerp(k[i].Scale, k[i + 1].Scale, u), Lerp(k[i].X, k[i + 1].X, u), Lerp(k[i].Y, k[i + 1].Y, u), Lerp(k[i].Rotation, k[i + 1].Rotation, u));
            }
        }

        return State(k[^1]);
    }

    private static TransformState State(TransformKey k) => new(k.Scale, k.X, k.Y, k.Rotation);

    private static double Lerp(double a, double b, double u) => a + ((b - a) * u);

    /// <summary>Smooth start and stop (smoothstep).</summary>
    public static double Ease(double u)
    {
        u = Math.Clamp(u, 0, 1);
        return u * u * (3 - (2 * u));
    }

    /// <summary>Copies zoom, position and rotation from another piece.</summary>
    public void CopyTransform(EditSegment other)
    {
        Scale = other.Scale;
        X = other.X;
        Y = other.Y;
        Rotation = other.Rotation;
        Keyframes = other.Keyframes.Select(k => new TransformKey { Time = k.Time, Scale = k.Scale, X = k.X, Y = k.Y, Rotation = k.Rotation }).ToList();
    }
}

/// <summary>One audio stream of the source (OBS can record game, mic, Discord on separate tracks).</summary>
public sealed class AudioTrackSettings
{
    public string Name { get; set; } = "";
    public double Volume { get; set; } = 1.0;
    public bool Muted { get; set; }
}

/// <summary>Extra music under the clip (mp3, wav, ...).</summary>
public sealed class MusicTrack
{
    public string Path { get; set; } = "";
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public double Volume { get; set; } = 0.25;

    /// <summary>Where on the timeline the music starts.</summary>
    public double StartAt { get; set; }

    public double FadeOutSeconds { get; set; } = 1.5;
    public bool Loop { get; set; } = true;
    public bool Muted { get; set; }
}

/// <summary>
/// Non-destructive edit of one video: which parts stay, how loud each audio track is, optional music.
/// The source file is never changed; the export renders a new file with ffmpeg.
/// </summary>
public sealed class EditProject
{
    public string Source { get; set; } = "";
    public double SourceDuration { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Frames per second of the source (keyframe zooms are computed per frame).</summary>
    public double FrameRate { get; set; } = 30;
    public List<EditSegment> Segments { get; set; } = [];
    public List<AudioTrackSettings> Tracks { get; set; } = [];
    public MusicTrack? Music { get; set; }

    /// <summary>Memes, sounds, texts, zooms ... on top (timeline times).</summary>
    public List<EffectItem> Effects { get; set; } = [];

    /// <summary>Fade from/to black at start and end of the cut, seconds (0 = off).</summary>
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }

    public double Duration => Segments.Sum(s => s.Duration);

    public static EditProject FromSource(string source, VideoInfo info) => new()
    {
        Source = Path.GetFullPath(source),
        SourceDuration = info.DurationSeconds,
        Width = info.Width,
        Height = info.Height,
        FrameRate = info.FrameRate,
        Segments = [new EditSegment { In = 0, Out = info.DurationSeconds }],
        Tracks = info.AudioTracks.Select(n => new AudioTrackSettings { Name = n }).ToList(),
    };

    /// <summary>Which segment and which source time a timeline position falls on.</summary>
    public (int Segment, double SourceTime) Locate(double timelineTime)
    {
        var t = Math.Clamp(timelineTime, 0, Duration);
        var start = 0.0;
        for (var i = 0; i < Segments.Count; i++)
        {
            var d = Segments[i].Duration;
            if (t < start + d || i == Segments.Count - 1)
            {
                return (i, Segments[i].In + Math.Min(t - start, d));
            }

            start += d;
        }

        return (-1, 0);
    }

    /// <summary>Timeline position of a source time, null if that part was cut out.</summary>
    public double? ToTimeline(double sourceTime)
    {
        var start = 0.0;
        foreach (var s in Segments)
        {
            if (sourceTime >= s.In && sourceTime < s.Out)
            {
                return start + sourceTime - s.In;
            }

            start += s.Duration;
        }

        return null;
    }

    public double SegmentStart(int index) => Segments.Take(index).Sum(s => s.Duration);

    /// <summary>Cuts the segment under the playhead in two. Too close to an edge (under 0.1 s) does nothing.</summary>
    public bool SplitAt(double timelineTime)
    {
        var (i, src) = Locate(timelineTime);
        if (i < 0)
        {
            return false;
        }

        var seg = Segments[i];
        if (src - seg.In < MinPiece || seg.Out - src < MinPiece)
        {
            return false;
        }

        var second = new EditSegment { In = src, Out = seg.Out };
        second.CopyTransform(seg);
        Segments.Insert(i + 1, second);
        seg.Out = src;
        return true;
    }

    public bool RemoveSegment(int index)
    {
        if (index < 0 || index >= Segments.Count || Segments.Count == 1)
        {
            return false;
        }

        var start = SegmentStart(index);
        var length = Segments[index].Duration;
        Segments.RemoveAt(index);
        RippleEffects(start, length);
        return true;
    }

    /// <summary>A stretch of the timeline was cut out: effects in it go, effects after it move up.</summary>
    private void RippleEffects(double from, double length)
    {
        Effects.RemoveAll(e => e.Start >= from && e.Start < from + length);
        foreach (var e in Effects.Where(e => e.Start >= from + length))
        {
            e.Start -= length;
        }
    }

    /// <summary>
    /// A copy with only <paramref name="length"/> seconds from <paramref name="from"/> on (for the quick preview), effects moved along.
    /// </summary>
    public EditProject PreviewPart(double from, double length)
    {
        var p = Clone();
        if (from > MinPiece)
        {
            p.TrimStartAt(from);
        }

        if (p.Duration > length)
        {
            p.TrimEndAt(length);
        }

        p.FadeIn = 0;
        p.FadeOut = 0;
        if (p.Music is { } m)
        {
            m.StartAt = Math.Max(0, m.StartAt - from);
        }

        return p;
    }

    /// <summary>Everything before the playhead goes (like "ripple trim start" in Premiere).</summary>
    public bool TrimStartAt(double timelineTime)
    {
        if (!SplitAt(timelineTime) && timelineTime <= MinPiece)
        {
            return false;
        }

        var keepFrom = Locate(timelineTime + 1e-6).Segment;
        if (keepFrom <= 0)
        {
            return false;
        }

        var removed = SegmentStart(keepFrom);
        Segments.RemoveRange(0, keepFrom);
        foreach (var e in Effects)
        {
            e.Start -= removed;
        }

        Effects.RemoveAll(e => e.End <= 0.05);
        foreach (var e in Effects.Where(e => e.Start < 0))
        {
            e.Duration = e.End;
            e.Start = 0;
        }

        return true;
    }

    /// <summary>Everything after the playhead goes.</summary>
    public bool TrimEndAt(double timelineTime)
    {
        if (!SplitAt(timelineTime) && Duration - timelineTime <= MinPiece)
        {
            return false;
        }

        var last = Locate(timelineTime - 1e-6).Segment;
        if (last < 0 || last >= Segments.Count - 1)
        {
            return false;
        }

        Segments.RemoveRange(last + 1, Segments.Count - last - 1);
        Effects.RemoveAll(e => e.Start >= Duration - 0.05);
        return true;
    }

    /// <summary>Moves a segment one place earlier or later.</summary>
    public bool MoveSegment(int index, int delta)
    {
        var target = index + delta;
        if (index < 0 || index >= Segments.Count || target < 0 || target >= Segments.Count)
        {
            return false;
        }

        (Segments[index], Segments[target]) = (Segments[target], Segments[index]);
        return true;
    }

    private const double MinPiece = 0.1;

    public EditProject Clone() => JsonSerializer.Deserialize<EditProject>(JsonSerializer.Serialize(this, UCutSettings.JsonOptions), UCutSettings.JsonOptions)!;

    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, UCutSettings.JsonOptions));

    public static EditProject Load(string path) =>
        JsonSerializer.Deserialize<EditProject>(File.ReadAllText(path), UCutSettings.JsonOptions) ?? throw new InvalidDataException(path);
}
