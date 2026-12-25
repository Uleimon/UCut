namespace UCut.Reels;

/// <summary>A kept piece of the source (In/Out in source seconds) and where it starts in the reel.</summary>
public sealed record ReelPiece(double In, double Out, double ReelStart)
{
    public double Seconds => Out - In;

    public double ReelEnd => ReelStart + Seconds;
}

/// <summary>
/// Ulei's rule "jede Pause über 0,15 s raus": inside the chosen story ranges only the stretches with sound (words or a loud voice,
/// e.g. laughing) are kept; silence longer than 0.15 s is cut out. Cuts never go through a word.
/// </summary>
public static class PauseCutter
{
    public const double MaxPause = 0.15;
    public const double Air = 0.05;

    /// <summary>Shortest piece worth keeping (shorter bits of sound are just clicks).</summary>
    internal const double MinPiece = 0.12;

    /// <param name="voiceLevel">Voice loudness (mic + voice chat) in dB per <paramref name="levelStep"/> seconds from 0 s on; may be empty.</param>
    public static List<ReelPiece> Cut(IReadOnlyList<TimeSpanRange> ranges, IReadOnlyList<ReelWord> words, IReadOnlyList<double> voiceLevel, double levelStep) =>
        Cut(ranges, words, voiceLevel, levelStep, MaxPause);

    /// <param name="maxPause">Silence up to this long stays in; longer silence is cut (a quarter second of it stays at each side when this is over half a second).</param>
    public static List<ReelPiece> Cut(IReadOnlyList<TimeSpanRange> ranges, IReadOnlyList<ReelWord> words, IReadOnlyList<double> voiceLevel, double levelStep, double maxPause)
    {
        var breath = maxPause > 0.5 ? 0.25 : 0;
        var threshold = SoundThreshold(voiceLevel);
        var pieces = new List<ReelPiece>();
        var reel = 0.0;
        foreach (var range in ranges.OrderBy(r => r.Start))
        {
            // sound islands inside the range: words (with a little air) and loud voice frames
            var spans = words.Where(w => w.End > range.Start && w.Start < range.End)
                             .Select(w => (Start: w.Start - Air, End: w.End + Air))
                             .ToList();
            for (var i = 0; i < voiceLevel.Count; i++)
            {
                var t = i * levelStep;
                if (t + levelStep > range.Start && t < range.End && voiceLevel[i] >= threshold)
                {
                    spans.Add((t, t + levelStep));
                }
            }

            spans = spans.Select(s => (Math.Max(range.Start, s.Start), Math.Min(range.End, s.End))).Where(s => s.Item2 > s.Item1).OrderBy(s => s.Item1).ToList();
            var merged = new List<(double Start, double End)>();
            foreach (var s in spans)
            {
                if (merged.Count > 0 && s.Start - merged[^1].End <= maxPause)
                {
                    merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, s.End));
                }
                else
                {
                    merged.Add(s);
                }
            }

            foreach (var (s0, e0) in merged.Where(m => m.End - m.Start >= MinPiece))
            {
                var start = Math.Max(range.Start, s0 - breath);
                var end = Math.Min(range.End, e0 + breath);
                if (pieces.Count > 0 && start < pieces[^1].Out)
                {
                    start = pieces[^1].Out;
                }

                pieces.Add(new ReelPiece(start, end, reel));
                reel += end - start;
            }
        }

        return pieces;
    }

    /// <summary>Loud enough to count as sound: 10 dB above the quiet level of the clip, at least -45 dB.</summary>
    internal static double SoundThreshold(IReadOnlyList<double> levels)
    {
        if (levels.Count == 0)
        {
            return double.MaxValue;
        }

        var sorted = levels.Order().ToList();
        var floor = sorted[(int)(sorted.Count * 0.2)];
        return Math.Max(-45, floor + 10);
    }

    /// <summary>Voice loudness in dB per step (mono samples of mic + voice chat).</summary>
    public static List<double> Levels(ReadOnlySpan<short> pcm, int sampleRate, double step)
    {
        var n = Math.Max(1, (int)(sampleRate * step));
        var result = new List<double>();
        for (var i = 0; i + n <= pcm.Length; i += n)
        {
            double sum = 0;
            foreach (var s in pcm.Slice(i, n))
            {
                sum += (double)s * s;
            }

            var rms = Math.Sqrt(sum / n) / 32768.0;
            result.Add(rms <= 1e-6 ? -120 : 20 * Math.Log10(rms));
        }

        return result;
    }

    /// <summary>Where a source time is in the reel, or null when it was cut out.</summary>
    public static double? ToReel(IReadOnlyList<ReelPiece> pieces, double source)
    {
        foreach (var p in pieces)
        {
            if (source >= p.In - 0.001 && source <= p.Out + 0.001)
            {
                return p.ReelStart + Math.Clamp(source - p.In, 0, p.Seconds);
            }
        }

        return null;
    }

    /// <summary>Like <see cref="ToReel"/>, but a cut-out time moves to the next kept moment (for effects that must not get lost).</summary>
    public static double? ToReelNearest(IReadOnlyList<ReelPiece> pieces, double source) =>
        ToReel(pieces, source) ?? pieces.FirstOrDefault(p => p.In > source)?.ReelStart ?? (pieces.Count > 0 && source > pieces[^1].Out ? pieces[^1].ReelEnd : null);

    /// <summary>A source range in reel time (clipped to what was kept). Null when nothing of it is in the reel.</summary>
    public static (double Start, double End)? RangeToReel(IReadOnlyList<ReelPiece> pieces, double start, double end)
    {
        var parts = pieces.Where(p => p.Out > start && p.In < end).ToList();
        if (parts.Count == 0)
        {
            return null;
        }

        var a = parts[0].ReelStart + Math.Max(0, start - parts[0].In);
        var b = parts[^1].ReelStart + Math.Min(parts[^1].Seconds, end - parts[^1].In);
        return b - a > 0.05 ? (a, b) : null;
    }

    /// <summary>Longest silence (dB below threshold) inside any kept piece, like Ulei's verify_pausen check.</summary>
    public static double LongestSilence(IReadOnlyList<ReelPiece> pieces, IReadOnlyList<ReelWord> words, IReadOnlyList<double> voiceLevel, double levelStep)
    {
        var threshold = SoundThreshold(voiceLevel);
        var longest = 0.0;
        foreach (var p in pieces)
        {
            var run = 0.0;
            for (var t = p.In; t < p.Out - 1e-9; t += levelStep)
            {
                var i = (int)(t / levelStep);
                var quiet = (i >= voiceLevel.Count || voiceLevel[i] < threshold)
                            && !words.Any(w => w.Start - Air <= t + levelStep && w.End + Air >= t);
                run = quiet ? run + Math.Min(levelStep, p.Out - t) : 0;
                longest = Math.Max(longest, run);
            }
        }

        return longest;
    }
}
