namespace UCut.App;

/// <summary>"läuft seit 12:04 · noch etwa 25 Min." for the progress line.</summary>
public static class JobClock
{
    /// <param name="elapsed">Time since the job started.</param>
    /// <param name="done">Finished items.</param>
    /// <param name="total">All items (0 = unknown).</param>
    public static string Text(TimeSpan elapsed, int done, int total)
    {
        var text = "läuft seit " + Clock(elapsed);
        if (total <= 0 || done >= total)
        {
            return text;
        }

        if (done == 0)
        {
            return text + " · Restzeit kommt nach dem ersten Clip";
        }

        var left = TimeSpan.FromSeconds(elapsed.TotalSeconds / done * (total - done));
        return text + " · noch etwa " + Rough(left) + $" (fertig gegen {DateTime.Now + left:HH:mm} Uhr)";
    }

    /// <summary>1:05 or 1:02:05.</summary>
    public static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    /// <summary>Rounded like a person says it: "1 Min.", "25 Min.", "2 Std. 10 Min.".</summary>
    public static string Rough(TimeSpan t)
    {
        if (t.TotalMinutes < 1)
        {
            return "1 Min.";
        }

        if (t.TotalHours < 1)
        {
            return $"{Math.Ceiling(t.TotalMinutes):0} Min.";
        }

        var minutes = (int)Math.Round(t.TotalMinutes / 5) * 5;
        return minutes % 60 == 0 ? $"{minutes / 60} Std." : $"{minutes / 60} Std. {minutes % 60} Min.";
    }
}
