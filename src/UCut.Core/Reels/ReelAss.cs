using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UCut.Captions;

namespace UCut.Reels;

/// <summary>A caption shown in the reel (reel seconds).</summary>
public sealed record ReelCaption(double Start, double End, string Text, Speaker Speaker);

/// <summary>
/// Text for a story reel as one ASS file: captions (Impact, white with black outline, 2-4 words, voice chat marked with 🎧),
/// the hook (normal case, white bold sans, one emoji; like Ulei's reference shorts), the big green punchline words and the end card.
/// </summary>
public static partial class ReelAss
{
    public const string Green = "#3DFF3D";
    private const string EmojiFont = "Segoe UI Emoji";

    /// <summary>Whisper's spellings of Ulei's name. They always become "ULEI".</summary>
    private static readonly string[] NameVariants = ["ula", "ulay", "ulai", "uli", "ulei", "uley", "ulli", "ullei", "uhlei", "ulej"];

    /// <summary>Applies caption_fix and the name rule to one word; punctuation around it stays.</summary>
    public static string Fix(string word, IReadOnlyDictionary<string, string> fixes)
    {
        var m = WordCore().Match(word);
        if (!m.Success)
        {
            return word;
        }

        var core = m.Groups["core"].Value;
        var key = core.ToLowerInvariant();
        var replaced = fixes.TryGetValue(key, out var to) ? to
            : NameVariants.Contains(key) ? "ULEI"
            : core;
        return m.Groups["pre"].Value + replaced + m.Groups["post"].Value;
    }

    [GeneratedRegex(@"^(?<pre>[^\p{L}\p{N}]*)(?<core>[\p{L}\p{N}'-]+)(?<post>[^\p{L}\p{N}]*)$")]
    private static partial Regex WordCore();

    /// <summary>Words in reel time grouped into captions: same speaker, 2-4 words, a new caption after . ? ! and after a gap.</summary>
    public static List<ReelCaption> Captions(IReadOnlyList<ReelWord> reelWords, double reelEnd)
    {
        var groups = new List<List<ReelWord>>();
        foreach (var w in reelWords.OrderBy(w => w.Start))
        {
            var cur = groups.Count > 0 ? groups[^1] : null;
            var breakHere = cur is null
                || cur.Count >= 4
                || cur[^1].Speaker != w.Speaker
                || w.Start - cur[^1].End > 0.6
                || (cur.Count >= 2 && cur[^1].Text.Length > 0 && ".?!…".Contains(cur[^1].Text[^1], StringComparison.Ordinal));
            if (breakHere)
            {
                groups.Add([w]);
            }
            else
            {
                cur!.Add(w);
            }
        }

        var result = new List<ReelCaption>();
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var start = g[0].Start;
            var end = Math.Min(reelEnd, g[^1].End + 0.3);
            if (i + 1 < groups.Count)
            {
                var next = groups[i + 1][0].Start;
                end = next - end < 0.3 ? next : Math.Min(end, next);
            }

            if (end - start > 0.05)
            {
                result.Add(new ReelCaption(start, end, string.Join(' ', g.Select(w => w.Text)), g[0].Speaker));
            }
        }

        return result;
    }

    /// <summary>Splits the hook into one or two lines (the colour stays with each word) that fit the picture.</summary>
    internal static List<List<(string Word, bool Green)>> HookLines(IReadOnlyList<HookPart> hook, string emoji, double fontSize, int width)
    {
        var words = hook.SelectMany(p => p.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => (Word: w, p.Green))).ToList();
        if (words.Count > 0 && words[0].Word.Length > 0)
        {
            words[0] = (char.ToUpperInvariant(words[0].Word[0]) + words[0].Word[1..], words[0].Green); // "Er dachte sicher"
        }

        if (words.Count == 0)
        {
            return [];
        }

        double W(string s) => HookWidth(s, fontSize) + (fontSize * 0.25);
        var extra = emoji.Length > 0 ? fontSize * 1.1 : 0;
        var maxWidth = width * 0.8;
        var all = string.Join(' ', words.Select(w => w.Word));
        if (W(all) + extra <= maxWidth || words.Count == 1)
        {
            return [words];
        }

        // two lines, as even as possible
        var best = 1;
        var bestWidth = double.MaxValue;
        for (var k = 1; k < words.Count; k++)
        {
            var a = W(string.Join(' ', words.Take(k).Select(w => w.Word)));
            var b = W(string.Join(' ', words.Skip(k).Select(w => w.Word))) + extra;
            if (Math.Max(a, b) < bestWidth)
            {
                (best, bestWidth) = (k, Math.Max(a, b));
            }
        }

        return [words.Take(best).ToList(), words.Skip(best).ToList()];
    }

    public static string Build(StoryPlan plan, IReadOnlyList<ReelCaption> captions, IReadOnlyList<(double Start, string Text)> pointe,
                               double reelSeconds, double hookSeconds, int width = 1080, int height = 1920)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine(ci, $"PlayResX: {width}");
        sb.AppendLine(ci, $"PlayResY: {height}");
        sb.AppendLine("WrapStyle: 2");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        var capSize = (int)Math.Round(width * 0.083);
        var hookSize = (int)Math.Round(width * HookSize);
        var pointeSize = (int)Math.Round(width * 0.17);
        sb.AppendLine(ci, $"Style: Cap,Impact,{capSize},&H00FFFFFF,&H00FFFFFF,&H00000000,&H80000000,0,0,0,0,100,100,1,0,1,{Math.Round(capSize * 0.11)},2,5,40,40,0,1");
        // hook like Ulei's reference shorts: normal case, bold sans, white with a thin dark edge and soft shadow
        sb.AppendLine(ci, $"Style: Hook,{HookFont},{hookSize},&H00FFFFFF,&H00FFFFFF,&H00000000,&H64000000,-1,0,0,0,100,100,0,0,1,{Math.Max(2, Math.Round(hookSize * 0.07))},2,5,40,40,0,1");
        sb.AppendLine(ci, $"Style: Pointe,Impact,{pointeSize},{Ass(Green)},{Ass(Green)},&H00000000,&H80000000,0,0,0,0,100,100,2,0,1,{Math.Round(pointeSize * 0.09)},4,5,40,40,0,1");
        sb.AppendLine("Style: Emoji,Arial,20,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1");
        sb.AppendLine(ci, $"Style: Card,Impact,{(int)(width * 0.16)},{Ass("#E3262E")},{Ass("#E3262E")},&H00000000,&H80000000,0,0,0,0,100,100,4,0,1,6,0,5,40,40,0,1");
        sb.AppendLine(ci, $"Style: CardSub,Arial,{(int)(width * 0.052)},&H00FFFFFF,&H00FFFFFF,&H00000000,&H80000000,-1,0,0,0,100,100,0,0,1,3,0,5,40,40,0,1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");
        var x = width / 2;

        // captions in the gameplay area, below Ulei's overlay band
        var capY = (int)(height * 0.77);
        var maxCap = width * 0.9;
        foreach (var c in captions)
        {
            var text = TextFit.Drawable(c.Text).ToUpperInvariant();
            if (text.Length == 0)
            {
                continue;
            }

            var k = TextFit.Scale(TextFit.Width(text, "Impact", capSize) + (c.Speaker == Speaker.Vc ? capSize * 1.2 : 0) + 20, maxCap);
            var fit = k < 1 ? string.Create(ci, $"\\fscx{Pct(k)}\\fscy{Pct(k)}") : "";
            var vc = c.Speaker == Speaker.Vc ? $"{{\\fn{EmojiFont}}}🎧{{\\r{(fit.Length > 0 ? fit : "")}}} " : "";
            sb.AppendLine(ci, $"Dialogue: 0,{T(c.Start)},{T(c.End)},Cap,,0,0,0,,{{\\pos({x},{capY}){fit}\\fscx{Pct(k * 0.85)}\\fscy{Pct(k * 0.85)}\\t(0,90,\\fscx{Pct(k)}\\fscy{Pct(k)})}}{vc}{Esc(text)}");
        }

        // hook: first seconds, a bit below the middle of the cam/game border (over the overlay band); the emoji drawn in colour
        var lines = HookLines(plan.Hook, plan.Emoji, hookSize, width);
        if (lines.Count > 0)
        {
            var drawn = ReelEmoji.CanDraw(plan.Emoji);
            var emojiSize = hookSize * 1.05;
            var gap = hookSize * 0.12; // emoji right after the last word, as in the references
            var space = Math.Max(1, HookWidth(" ", hookSize));
            var reserve = (int)Math.Ceiling((gap + emojiSize) / space);
            var parts = lines.Select((line, li) =>
            {
                var t = string.Join(' ', line.Select(w => Esc(w.Word))); // all white, as in the references
                if (li != lines.Count - 1 || plan.Emoji.Length == 0)
                {
                    return t;
                }

                return drawn ? t + string.Concat(Enumerable.Repeat("\\h", reserve)) : $"{t} {{\\fn{EmojiFont}}}{Esc(plan.Emoji)}{{\\fn{HookFont}}}";
            });
            var lineWidths = lines.Select(l => HookWidth(string.Join(' ', l.Select(w => w.Word)), hookSize)).ToList();
            var widest = lineWidths.Select((w, i) => i == lines.Count - 1 && plan.Emoji.Length > 0 ? w + (reserve * space) : w).Max();
            var k = TextFit.Scale(widest + 30, width * 0.9);
            var fit = k < 1 ? string.Create(ci, $"\\fscx{Pct(k)}\\fscy{Pct(k)}") : "";
            var hookY = (int)(height * HookY);
            var hookEnd = T(Math.Min(hookSeconds, reelSeconds));
            sb.AppendLine(ci, $"Dialogue: 2,{T(0)},{hookEnd},Hook,,0,0,0,,{{\\pos({x},{hookY}){fit}\\fad(0,200)}}{string.Join("\\N", parts)}");
            if (drawn)
            {
                var lineHeight = hookSize * 1.2 * k;
                var lastY = hookY + ((lines.Count - 1) / 2.0 * lineHeight);
                var tw = lineWidths[^1] * k;
                var total = tw + (reserve * space * k);
                var ex = x - (total / 2) + tw + (gap * k);
                var es = emojiSize * k;
                sb.Append(ReelEmoji.Dialogues(plan.Emoji, ex + (es / 2), lastY, es, T(0), hookEnd, 5, "\\fad(0,200)"));
            }
        }

        // punchline words: big, green, pop
        foreach (var (start, text) in pointe)
        {
            var t = TextFit.Drawable(text).ToUpperInvariant();
            var k = TextFit.Scale(TextFit.Width(t, "Impact", pointeSize) + 30, width * 0.92);
            sb.AppendLine(ci, $"Dialogue: 3,{T(start)},{T(Math.Min(reelSeconds, start + 1.3))},Pointe,,0,0,0,,{{\\pos({x},{(int)(height * 0.5)})\\fscx{Pct(0.5 * k)}\\fscy{Pct(0.5 * k)}\\t(0,120,\\fscx{Pct(1.12 * k)}\\fscy{Pct(1.12 * k)})\\t(120,220,\\fscx{Pct(k)}\\fscy{Pct(k)})\\fad(0,150)}}{Esc(t)}");
        }

        // end card (3 s after the story)
        var end = reelSeconds + EndCardSeconds;
        sb.AppendLine(ci, $"Dialogue: 4,{T(reelSeconds)},{T(end)},Card,,0,0,0,,{{\\pos({x},{(int)(height * 0.42)})\\fscx70\\fscy70\\t(0,200,\\fscx100\\fscy100)}}ULEIMON");
        sb.AppendLine(ci, $"Dialogue: 4,{T(reelSeconds + 0.25)},{T(end)},CardSub,,0,0,0,,{{\\pos({x},{(int)(height * 0.53)})\\fad(200,0)}}Twitch: Uleimon\\NYouTube: Uleimon");
        return sb.ToString();
    }

    public const double EndCardSeconds = 3;

    /// <summary>Height of the hook's middle (Ulei: a bit lower than at first, 0.44).</summary>
    public const double HookY = 0.49;

    /// <summary>Hook font and size (share of the width), taken from Ulei's reference shorts (2026-12-25).</summary>
    public const string HookFont = "Arial";

    public const double HookSize = 0.072;

    // libass sizes a font by its line height (Arial: 1.15 em), so the letters are narrower than TextFit's em-based estimate
    private static double HookWidth(string text, double fontSize) => TextFit.Width(text, HookFont, fontSize) / 1.15;

    private static int Pct(double f) => (int)Math.Round(f * 100);

    private static string Ass(string hex) => "&H00" + CaptionBuilder.ToAssColor(hex)[2..^1];

    private static string T(double s) => CaptionBuilder.FormatTime(s);

    private static string Esc(string text) => text.Replace("{", "(", StringComparison.Ordinal).Replace("}", ")", StringComparison.Ordinal).Replace("\\", "/", StringComparison.Ordinal);
}
