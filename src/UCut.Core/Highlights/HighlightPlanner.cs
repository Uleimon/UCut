using UCut.Analysis;
using UCut.Transcription;

namespace UCut.Highlights;

/// <summary>A stretch of the source video in the highlight video: Speed 1 = normal (talking), more = time-lapse.</summary>
public sealed record HighlightPart(double Start, double End, double Speed)
{
    public double SourceSeconds => End - Start;

    public double OutputSeconds => SourceSeconds / Speed;

    public bool Fast => Speed > 1.01;
}

/// <summary>A scene worth keeping: speech (with its words) or a loud/laughing moment without words.</summary>
public sealed record HighlightScene(double Start, double End, double Score, string Text, string Why)
{
    public double Seconds => End - Start;
}

/// <summary>The finished plan: parts in video order and the words moved to the highlight video's time.</summary>
public sealed record HighlightPlan(IReadOnlyList<HighlightPart> Parts, IReadOnlyList<Word> Words, IReadOnlyList<HighlightScene> Scenes)
{
    public double Seconds => Parts.Sum(p => p.OutputSeconds);
}

/// <summary>
/// Turns a long gameplay video into one short video (like Opus Clip / Eklipse highlight videos):
/// the best scenes where someone talks play at normal speed with subtitles, everything between them runs as a
/// short time-lapse, and the boring rest is left out.
/// </summary>
public static class HighlightPlanner
{
    /// <summary>Words closer together than this belong to the same scene.</summary>
    internal const double SceneGap = 1.5;

    /// <summary>Kept before the first and after the last word of a scene.</summary>
    internal const double LeadIn = 0.35;
    internal const double Tail = 0.7;

    /// <summary>Gaps between kept scenes shorter than this play normally (a time-lapse of one second looks like a glitch).</summary>
    internal const double MinFastGap = 2.5;

    /// <summary>A time-lapse lasts this long in the video at most / at least, whatever it covers.</summary>
    internal const double MaxFastSeconds = 2.5;
    internal const double MinFastSeconds = 0.8;

    /// <summary>The time-lapse runs at least this fast.</summary>
    internal const double MinSpeed = 4;

    /// <summary>Scenes from the speech and the loud/laughing moments, with a score (more words, laughs and screams = better).</summary>
    public static List<HighlightScene> Scenes(IReadOnlyList<Word> words, IReadOnlyList<Moment> moments, double duration)
    {
        var scenes = new List<HighlightScene>();
        var current = new List<Word>();
        void Close()
        {
            if (current.Count == 0)
            {
                return;
            }

            var start = Math.Max(0, current[0].Start - LeadIn);
            var end = Math.Min(duration, current[^1].End + Tail);
            var text = string.Join(' ', current.Select(w => w.Text));
            var hits = moments.Where(m => m.Peak >= start - 1 && m.Peak <= end + 3).ToList();
            var score = Math.Pow(current.Count, 0.7) + hits.Sum(m => 2.5 * m.Score)
                        + (text.Contains('!', StringComparison.Ordinal) ? 1 : 0) + (text.Contains('?', StringComparison.Ordinal) ? 0.5 : 0);
            var why = hits.Count > 0 ? string.Join(" + ", hits.Select(h => h.Why).Distinct()) : "Reden";

            // a reaction right after talking (laugh, scream) belongs to the scene
            if (hits.Count > 0)
            {
                end = Math.Min(duration, Math.Max(end, hits.Max(h => h.Peak) + 1.5));
            }

            scenes.Add(new HighlightScene(start, end, score, text, why));
            current = [];
        }

        foreach (var w in words)
        {
            if (current.Count > 0 && w.Start - current[^1].End > SceneGap)
            {
                Close();
            }

            current.Add(w);
        }

        Close();

        // loud or laughing moments without any words (screaming, cheering) are scenes too
        foreach (var m in moments)
        {
            if (!scenes.Any(s => m.Peak >= s.Start - 1 && m.Peak <= s.End + 1))
            {
                scenes.Add(new HighlightScene(Math.Max(0, m.Peak - 3), Math.Min(duration, m.Peak + 2), 2.5 * m.Score, "", m.Why));
            }
        }

        return [.. MergeOverlaps(scenes.OrderBy(s => s.Start))];
    }

    private static IEnumerable<HighlightScene> MergeOverlaps(IEnumerable<HighlightScene> ordered)
    {
        HighlightScene? last = null;
        foreach (var s in ordered)
        {
            if (last is not null && s.Start <= last.End)
            {
                last = new HighlightScene(last.Start, Math.Max(last.End, s.End), last.Score + s.Score, $"{last.Text} {s.Text}".Trim(), last.Why == s.Why ? last.Why : $"{last.Why} + {s.Why}");
                continue;
            }

            if (last is not null)
            {
                yield return last;
            }

            last = s;
        }

        if (last is not null)
        {
            yield return last;
        }
    }

    /// <summary>
    /// Picks the scenes for a video of about <paramref name="targetSeconds"/> and lays out the parts.
    /// <paramref name="preferred"/> = scene indexes in the order Claude likes them (null = by score).
    /// </summary>
    public static HighlightPlan Plan(IReadOnlyList<HighlightScene> scenes, IReadOnlyList<Word> words, double duration, double targetSeconds, IReadOnlyList<int>? preferred = null)
    {
        if (scenes.Count == 0 || duration <= 0)
        {
            return new HighlightPlan([], [], []);
        }

        // order of preference: Claude's picks first, then by score
        var order = (preferred ?? []).Where(i => i >= 0 && i < scenes.Count).Distinct().ToList();
        order.AddRange(Enumerable.Range(0, scenes.Count).Where(i => !order.Contains(i)).OrderByDescending(i => scenes[i].Score / Math.Sqrt(Math.Max(1, scenes[i].Seconds))));

        // a single scene longer than the whole video is shortened at a word end
        var usable = scenes.Select(s => s.Seconds > targetSeconds * 0.7 ? Shorten(s, words, targetSeconds * 0.7) : s).ToList();

        var chosen = new List<int>();
        foreach (var i in order)
        {
            var trial = chosen.Append(i).ToList();
            var plan = Layout(trial.Select(k => usable[k]).OrderBy(s => s.Start).ToList(), duration);
            if (plan.Sum(p => p.OutputSeconds) <= targetSeconds * 1.08 || chosen.Count == 0)
            {
                chosen = trial;
            }
        }

        var kept = chosen.Select(k => usable[k]).OrderBy(s => s.Start).ToList();
        var parts = Layout(kept, duration);
        return new HighlightPlan(parts, MoveWords(parts, words), kept);
    }

    private static HighlightScene Shorten(HighlightScene s, IReadOnlyList<Word> words, double max)
    {
        var inside = words.Where(w => w.Start >= s.Start && w.End <= s.End).ToList();
        var end = s.Start + max;

        // prefer the end of a sentence, else the last whole word
        var cut = inside.LastOrDefault(w => w.End + Tail <= end && w.Text.Length > 0 && ".!?".Contains(w.Text[^1], StringComparison.Ordinal))
                  ?? inside.LastOrDefault(w => w.End + Tail <= end);
        var newEnd = cut is null ? end : cut.End + Tail;
        return s with { End = Math.Min(s.End, newEnd) };
    }

    /// <summary>Normal parts for the scenes, time-lapse parts for the gaps between them (and before the first one).</summary>
    internal static List<HighlightPart> Layout(List<HighlightScene> kept, double duration)
    {
        var parts = new List<HighlightPart>();
        var pos = 0.0;
        foreach (var s in kept)
        {
            var gap = s.Start - pos;
            if (parts.Count > 0 && gap < MinFastGap)
            {
                // short gap: just keep playing
                var last = parts[^1];
                parts[^1] = last with { End = s.End };
                pos = s.End;
                continue;
            }

            if (gap >= MinFastGap || (parts.Count == 0 && gap >= 1))
            {
                parts.Add(new HighlightPart(pos, s.Start, FastSpeed(gap)));
            }
            else if (parts.Count == 0 && gap > 0)
            {
                // less than a second before the first scene: play it normally
                parts.Add(new HighlightPart(pos, s.End, 1));
                pos = s.End;
                continue;
            }

            parts.Add(new HighlightPart(s.Start, s.End, 1));
            pos = s.End;
        }

        _ = duration;
        return parts.Where(p => p.End - p.Start > 0.05).ToList();
    }

    /// <summary>How fast a gap of <paramref name="gap"/> seconds runs: it lasts about an eighth, between 0.8 and 2.5 s.</summary>
    internal static double FastSpeed(double gap)
    {
        var shown = Math.Clamp(gap / 8, MinFastSeconds, MaxFastSeconds);
        return Math.Max(MinSpeed, gap / shown);
    }

    /// <summary>Words of the normal parts, moved to where they are in the highlight video. Time-lapse parts have no words.</summary>
    internal static List<Word> MoveWords(IReadOnlyList<HighlightPart> parts, IReadOnlyList<Word> words)
    {
        var result = new List<Word>();
        var outPos = 0.0;
        foreach (var p in parts)
        {
            if (!p.Fast)
            {
                foreach (var w in words.Where(w => w.Start >= p.Start && w.Start < p.End))
                {
                    var start = outPos + (w.Start - p.Start);
                    var end = outPos + (Math.Min(w.End, p.End) - p.Start);
                    result.Add(new Word(w.Text, start, Math.Max(end, start + 0.05)));
                }
            }

            outPos += p.OutputSeconds;
        }

        return result;
    }
}
