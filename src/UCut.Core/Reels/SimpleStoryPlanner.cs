namespace UCut.Reels;

/// <summary>
/// Story without AI: the loudest moment of the voices (laugh, scream) is the punchline, the 25 seconds before it are the build-up,
/// a short reaction follows. Punch-ins go on the next loudest moments. Weaker than Claude, but free and always there.
/// </summary>
public static class SimpleStoryPlanner
{
    public const double BuildUp = 26;
    public const double Reaction = 3.5;

    /// <summary>Voice loudness smoothed over about half a second.</summary>
    internal static double[] Smooth(IReadOnlyList<double> levels, int window)
    {
        var result = new double[levels.Count];
        for (var i = 0; i < levels.Count; i++)
        {
            var a = Math.Max(0, i - (window / 2));
            var b = Math.Min(levels.Count, i + (window / 2) + 1);
            var sum = 0.0;
            for (var k = a; k < b; k++)
            {
                sum += levels[k];
            }

            result[i] = sum / (b - a);
        }

        return result;
    }

    /// <summary>Times (seconds) of the loudest moments, at least <paramref name="gap"/> seconds apart, loudest first.</summary>
    internal static List<(double Time, double Db)> Peaks(double[] smooth, double step, double from, double to, double gap, int max)
    {
        var order = Enumerable.Range(0, smooth.Length).Where(i => i * step >= from && i * step <= to).OrderByDescending(i => smooth[i]);
        var peaks = new List<(double Time, double Db)>();
        foreach (var i in order)
        {
            var t = i * step;
            if (peaks.All(p => Math.Abs(p.Time - t) >= gap))
            {
                peaks.Add((t, smooth[i]));
                if (peaks.Count >= max)
                {
                    break;
                }
            }
        }

        return peaks;
    }

    public static StoryAnswer Plan(string videoName, double duration, IReadOnlyList<ReelWord> words, IReadOnlyList<double> levels, double step)
    {
        if (levels.Count == 0 || words.Count < 4)
        {
            return new StoryAnswer([], "Ohne KI braucht UClip gesprochene Wörter und Ton zum Auswerten; hier ist fast nichts zu hören.");
        }

        var smooth = Smooth(levels, (int)Math.Max(1, 0.5 / step));
        var quiet = smooth.Order().ElementAt(smooth.Length / 5);
        var top = Peaks(smooth, step, Math.Min(8, duration / 3), duration - 0.5, 4, 1);
        if (top.Count == 0 || top[0].Db < quiet + 12)
        {
            return new StoryAnswer([], "Keine Stelle, die deutlich lauter ist (kein Lacher, kein Schrei). Ohne KI findet UClip hier keine Story.");
        }

        var pointe = top[0].Time;
        var start = Math.Max(0, pointe - BuildUp);
        var end = Math.Min(duration, pointe + Reaction);

        // begin with a sentence, not in the middle of one: first word start after a gap of 0.7 s
        var opener = words.Where(w => w.Start >= start && w.Start < pointe - 8)
                          .FirstOrDefault(w => !words.Any(o => o.End > w.Start - 0.7 && o.End <= w.Start && o != w));
        if (opener is not null)
        {
            start = opener.Start;
        }

        var punch = Peaks(smooth, step, start + 1, end, 2.5, 5)
            .Where(p => p.Db >= quiet + 10)
            .Take(3)
            .Select(p => new PunchIn(Math.Max(start, p.Time - 0.4), Math.Min(end, p.Time + 1.4), p.Db >= top[0].Db - 2))
            .OrderBy(p => p.Start)
            .ToList();

        var word = words.Where(w => w.End >= pointe - 1.2 && w.Start <= pointe + 0.4).OrderBy(w => Math.Abs(w.Start - pointe)).FirstOrDefault();
        var shout = word is null ? "" : new string(word.Text.Where(c => char.IsLetterOrDigit(c) || c == '\'').ToArray());
        var laugh = word is null || shout.Length < 2;
        var plan = new StoryPlan
        {
            Title = $"{(laugh ? "Ich konnte nicht mehr" : "Das Ende")} ({Path.GetFileNameWithoutExtension(videoName)})",
            Story = "Ohne KI gewählt: die lauteste Stelle (Lachen oder Schreien) mit dem Aufbau davor.",
            Hook = [new HookPart("Wartet auf das", false), new HookPart("Ende", true)],
            Emoji = laugh ? "😭" : "🫣",
            Ranges = [new TimeSpanRange(start, end)],
            Big = punch,
            SlowZoom = pointe - 3.5 > start ? [new TimeSpanRange(pointe - 3.5, pointe - 0.2)] : [],
            Pointe = laugh ? [] : [new Pointe(word!.Start, shout)],
            Sfx = [new Sfx("riser_to", pointe - 0.2), new Sfx("boom", pointe)],
            Hashtags = ["gaming", "funny", "uleimon"],
        };
        return new StoryAnswer([plan], null);
    }
}
