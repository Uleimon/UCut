using System.Globalization;
using System.Text.Json;

namespace UCut.Reels;

/// <summary>Who said a word: ULEI on the mic (track 1) or the voice chat (track 2).</summary>
public enum Speaker
{
    Ich,
    Vc,
}

/// <summary>A spoken word with its speaker (source seconds).</summary>
public sealed record ReelWord(string Text, double Start, double End, Speaker Speaker);

/// <summary>One part of the hook line: text and whether it is the green keyword.</summary>
public sealed record HookPart(string Text, bool Green);

public sealed record TimeSpanRange(double Start, double End)
{
    public double Seconds => End - Start;

    public bool Contains(double t) => t >= Start && t < End;
}

/// <summary>Full-screen facecam punch-in (source seconds).</summary>
public sealed record PunchIn(double Start, double End, bool Shake);

/// <summary>Big green word(s) right on the punchline word (source seconds).</summary>
public sealed record Pointe(double Start, string Text);

/// <summary>Sound effect: womp (fail), riser (ends at Time), boom (punchline).</summary>
public sealed record Sfx(string Kind, double Time);

/// <summary>Boring gameplay before <paramref name="Before"/> (source time) is replaced by footage from <paramref name="BrollStart"/> on.</summary>
public sealed record ReplaceGameplay(double Before, double BrollStart);

/// <summary>
/// One reel as Claude planned it, following Ulei's "Auto-Schnitt" instructions. All times are seconds of the source video.
/// </summary>
public sealed class StoryPlan
{
    public string Title { get; set; } = "";
    public string Story { get; set; } = "";
    public List<HookPart> Hook { get; set; } = [];
    public string Emoji { get; set; } = "";
    public List<TimeSpanRange> Ranges { get; set; } = [];
    public List<PunchIn> Big { get; set; } = [];
    public List<TimeSpanRange> SlowZoom { get; set; } = [];
    public List<Pointe> Pointe { get; set; } = [];
    public List<Sfx> Sfx { get; set; } = [];
    public ReplaceGameplay? ReplaceGameplay { get; set; }
    public List<TimeSpanRange> CaptionSkip { get; set; } = [];
    public Dictionary<string, string> CaptionFix { get; set; } = [];
    public List<string> Hashtags { get; set; } = [];

    /// <summary>Good moments that were not used (for another reel), as text for the storyboard.</summary>
    public List<string> Unused { get; set; } = [];

    /// <summary>Claude (key), Claude Code (subscription) or the simple planner without AI.</summary>
    public string PlannedBy { get; set; } = "";

    public string HookText => string.Join(' ', Hook.Select(h => h.Text));
}

/// <summary>Claude's answer: up to two reels, or the reason why the video has no story.</summary>
public sealed record StoryAnswer(IReadOnlyList<StoryPlan> Reels, string? SkipReason);

public static class StoryPlanJson
{
    private static double D(JsonElement e, string name, double fallback = 0) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    private static string S(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static List<JsonElement> A(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray()] : [];

    private static List<TimeSpanRange> Ranges(JsonElement e, string name) =>
        A(e, name).Select(r => new TimeSpanRange(D(r, "start"), D(r, "end"))).Where(r => r.End > r.Start).OrderBy(r => r.Start).ToList();

    /// <summary>Reads Claude's JSON answer; broken entries are dropped, times are kept inside the video.</summary>
    public static StoryAnswer Parse(string json, double duration)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var reels = new List<StoryPlan>();
        foreach (var r in A(root, "reels").Take(2))
        {
            var plan = new StoryPlan
            {
                Title = S(r, "title").Trim(),
                Story = S(r, "story").Trim(),
                Emoji = S(r, "emoji").Trim(),
                Hook = A(r, "hook").Select(h => new HookPart(S(h, "text").Trim(), S(h, "color") == "green")).Where(h => h.Text.Length > 0).ToList(),
                Ranges = Ranges(r, "ranges").Select(x => new TimeSpanRange(Math.Max(0, x.Start), Math.Min(duration, x.End))).Where(x => x.Seconds > 0.1).ToList(),
                Big = A(r, "big").Select(b => new PunchIn(D(b, "start"), D(b, "end"), b.TryGetProperty("shake", out var sh) && sh.ValueKind == JsonValueKind.True))
                                 .Where(b => b.End > b.Start).ToList(),
                SlowZoom = Ranges(r, "slow_zoom"),
                Pointe = A(r, "pointe").Select(p => new Pointe(D(p, "time"), S(p, "text").Trim())).Where(p => p.Text.Length > 0).ToList(),
                Sfx = A(r, "sfx").Select(s => new Sfx(S(s, "kind"), D(s, "time"))).Where(s => s.Kind is "womp" or "riser_to" or "boom").ToList(),
                CaptionSkip = Ranges(r, "caption_skip"),
                Hashtags = A(r, "hashtags").Where(h => h.ValueKind == JsonValueKind.String).Select(h => h.GetString()!.Trim().TrimStart('#')).Where(h => h.Length > 0).ToList(),
                Unused = A(r, "unused").Where(h => h.ValueKind == JsonValueKind.String).Select(h => h.GetString()!).ToList(),
            };
            if (r.TryGetProperty("replace_gameplay", out var rg) && rg.ValueKind == JsonValueKind.Object
                && !(rg.TryGetProperty("use", out var use) && use.ValueKind == JsonValueKind.False) && D(rg, "before") > 0)
            {
                plan.ReplaceGameplay = new ReplaceGameplay(D(rg, "before"), D(rg, "broll_start"));
            }

            foreach (var f in A(r, "caption_fix"))
            {
                var from = S(f, "from").Trim().ToLowerInvariant();
                if (from.Length > 0)
                {
                    plan.CaptionFix[from] = S(f, "to");
                }
            }

            if (plan.Ranges.Count > 0)
            {
                reels.Add(plan);
            }
        }

        var skip = S(root, "skip_reason");
        return new StoryAnswer(reels, skip.Length > 0 ? skip : null);
    }

    public static string Time(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
}
