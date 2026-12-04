using System.Globalization;

namespace UCut.Editing;

/// <summary>
/// Big-streamer style: at the loudest moment (a scream, a jumpscare reaction) the cam fills the whole picture,
/// zoomed in, for about 3 seconds; then the normal layout comes back.
/// Start/End are clip seconds (after the cut), CamEdge is where the cam ends (fraction of the height, cam at the top).
/// </summary>
public sealed record ReactionPlan(double Peak, double Start, double End, double CamEdge)
{
    /// <summary>Filter: cam strip of <paramref name="camSource"/> cropped to 9:16 and filling the picture, shown over <paramref name="current"/>.</summary>
    public string Filter(string camSource, string current, string output, int width, int height)
    {
        var ci = CultureInfo.InvariantCulture;
        var e = CamEdge.ToString("0.####", ci);
        // The 9:16 cut of the cam strip already is a strong zoom (about 3x); more would cut off the chin.
        return $"{camSource}crop=w='trunc(ih*{e}*9/32)*2':h='trunc(ih*{e}/2)*2':x='(iw-ow)/2':y=0,"
               + $"scale={width}:{height},unsharp=5:5:0.5,setsar=1[rcam];"
               + $"{current}[rcam]overlay=0:0:enable='between(t,{Start.ToString("0.###", ci)},{End.ToString("0.###", ci)})'{output}";
    }
}

public static class ReactionZoom
{
    /// <summary>Loudness window used to find the peak (seconds).</summary>
    private const double Window = 0.1;

    /// <summary>
    /// Decides whether the style fits: a clear peak that is much louder than the rest of the clip (at least
    /// <paramref name="minRatio"/> times the typical level), not right at the start (the hook is shown there) and loud in absolute terms.
    /// Null = no such moment, the clip stays as it is.
    /// </summary>
    public static ReactionPlan? Plan(short[] pcm, int sampleRate, double duration, double? camEdge, double minRatio = 4)
    {
        if (camEdge is not { } edge || edge < 0.2 || edge > 0.7 || pcm.Length == 0 || duration < 6)
        {
            return null;
        }

        var size = Math.Max(1, (int)(sampleRate * Window));
        var levels = new List<double>();
        for (var i = 0; i + size <= pcm.Length; i += size)
        {
            double sum = 0;
            for (var j = i; j < i + size; j++)
            {
                sum += (double)pcm[j] * pcm[j];
            }

            levels.Add(Math.Sqrt(sum / size));
        }

        if (levels.Count < 20)
        {
            return null;
        }

        var sorted = levels.Order().ToList();
        var typical = Math.Max(200, sorted[sorted.Count / 2]);
        // Peak = loudest 0.3 s (three windows), so a single click does not count.
        var bestIndex = -1;
        var best = 0.0;
        for (var i = 1; i < levels.Count - 1; i++)
        {
            var t = i * Window;
            if (t < 3.5 || t > duration - 1.5)
            {
                continue;
            }

            var v = (levels[i - 1] + levels[i] + levels[i + 1]) / 3;
            if (v > best)
            {
                best = v;
                bestIndex = i;
            }
        }

        if (bestIndex < 0 || best < 6000 || best < typical * minRatio)
        {
            return null;
        }

        var peak = bestIndex * Window;
        return new ReactionPlan(peak, Math.Max(0, peak - 0.4), Math.Min(duration, peak + 2.6), edge);
    }
}
