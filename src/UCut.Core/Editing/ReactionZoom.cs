using System.Globalization;

namespace UCut.Editing;

/// <summary>
/// Big-streamer style: at the loudest moment (a scream, a jumpscare reaction) the cam fills the whole picture,
/// zoomed in, for about 3 seconds; then the normal layout comes back.
/// Start/End are clip seconds (after the cut), CamEdge is where the cam ends (fraction of the height, cam at the top).
/// </summary>
public sealed record ReactionPlan(double Peak, double Start, double End, double CamEdge)
{
    /// <summary>Face centre inside the cam strip (fractions of its width/height); null = not found, show the strip centred.</summary>
    public (double X, double Y)? Face { get; init; }

    /// <summary>
    /// Filter: a 3:4 cut of the cam strip around the face, as wide as the picture, moved so the face is in the middle;
    /// above/below a blurred, darker copy of the normal picture (the captions sit there). Shown over <paramref name="current"/>.
    /// </summary>
    public string Filter(string camSource, string current, string output, int width, int height)
    {
        var ci = CultureInfo.InvariantCulture;
        return ReactionZoom.CamFill(camSource, "[rcam]", width, height, CamEdge, Face, "r") + ";"
               + $"{current}[rcam]overlay=0:0:enable='between(t,{Start.ToString("0.###", ci)},{End.ToString("0.###", ci)})'{output}";
    }
}

public static class ReactionZoom
{
    /// <summary>
    /// The cam as the whole picture: a 3:4 cut of the cam strip (top <paramref name="camEdge"/> of the height) around the face,
    /// as wide as the picture, the face in the middle; above/below a blurred, darker copy of the cam.
    /// <paramref name="p"/> makes the inner labels unique.
    /// </summary>
    public static string CamFill(string source, string output, int width, int height, double camEdge, (double X, double Y)? face, string p)
    {
        var ci = CultureInfo.InvariantCulture;
        var e = camEdge.ToString("0.####", ci);
        var fx = (face?.X ?? 0.5).ToString("0.###", ci);
        var bigHeight = (int)Math.Round(width * 4.0 / 3 / 2) * 2;
        var y = (int)Math.Round(height / 2.0 - (face?.Y ?? 0.6) * bigHeight);
        y = Math.Clamp(y, -(int)(bigHeight * 0.25), Math.Max(0, height - bigHeight));
        return $"{source}split=2[{p}a][{p}b];"
               + $"[{p}a]crop=w='trunc(ih*{e}*3/8)*2':h='trunc(ih*{e}/2)*2':x='max(0,min(iw-ow,iw*{fx}-ow/2))':y=0,scale={width}:{bigHeight},unsharp=5:5:0.4[{p}big];"
               + $"[{p}b]crop=w=iw:h='trunc(ih*{e}/2)*2':x=0:y=0,scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height},boxblur=40:2,eq=brightness=-0.3[{p}bg];"
               + $"[{p}bg][{p}big]overlay=0:{y},setsar=1{output}";
    }

    /// <summary>
    /// Finds the face in an RGB picture of the cam strip by skin colour (YCbCr range): centre of the skin pixels.
    /// Null when there is too little skin (no person, dark room).
    /// </summary>
    public static (double X, double Y)? FindFace(byte[] rgb, int width, int height)
    {
        double sx = 0, sy = 0;
        var n = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 3;
                double r = rgb[i], g = rgb[i + 1], b = rgb[i + 2];
                var luma = 0.299 * r + 0.587 * g + 0.114 * b;
                var cb = 128 - 0.168736 * r - 0.331264 * g + 0.5 * b;
                var cr = 128 + 0.5 * r - 0.418688 * g - 0.081312 * b;
                if (cr is > 135 and < 180 && cb is > 85 and < 135 && luma > 50)
                {
                    sx += x;
                    sy += y;
                    n++;
                }
            }
        }

        return n < width * height * 0.02 ? null : (sx / n / width, sy / n / height);
    }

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
