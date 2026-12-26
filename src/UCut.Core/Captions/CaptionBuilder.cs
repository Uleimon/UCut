using System.Globalization;
using System.Text;
using UCut.Settings;
using UCut.Transcription;

namespace UCut.Captions;

/// <summary>Big word shown at the reaction moment (clip seconds).</summary>
public sealed record TextPunch(double Start, double End, string Text);

/// <summary>One caption shown on screen: a group of words with one of them highlighted.</summary>
public sealed record CaptionEvent(double Start, double End, IReadOnlyList<string> Words, int HighlightIndex)
{
    /// <summary>Size factor (at most 1) so the line fits into the picture.</summary>
    public double Scale { get; init; } = 1.0;
}

/// <summary>
/// Builds TikTok-style word-by-word captions as an ASS subtitle file.
/// Rule from Ulei's first test: captions must never overlap. Every caption ends exactly when the next one starts.
/// </summary>
public sealed class CaptionBuilder(CaptionSettings settings)
{
    /// <summary>The chosen caption look; "Klassik" takes font, colour and capitals from the settings.</summary>
    private CaptionStyle Style { get; } = CaptionStyles.Find(settings.Style) is { Name: "Klassik" } k
        ? k with { Font = settings.Font, Highlight = settings.HighlightColor, Uppercase = settings.Uppercase }
        : CaptionStyles.Find(settings.Style);

    /// <summary>Gaps shorter than this are bridged so the text does not flicker.</summary>
    internal const double BridgeGapSeconds = 0.3;

    /// <summary>How long the last word of a group stays visible after it was spoken.</summary>
    internal const double HoldSeconds = 0.15;

    /// <summary>A pause longer than this starts a new caption line, so a line never shows words said seconds later.</summary>
    internal const double PauseBreakSeconds = 0.8;

    /// <summary>Caption font size in pixels for a video <paramref name="videoWidth"/> wide.</summary>
    private double FontPixels(int videoWidth) => settings.FontSize * (videoWidth / 910.0) * Style.SizeFactor;

    /// <summary>Widest a caption line may be: 90 % of the picture.</summary>
    private static double MaxLineWidth(int videoWidth) => videoWidth * 0.9;

    /// <summary>Estimated on-screen width of a caption line incl. outline and the 110 % pop of the spoken word.</summary>
    private double LineWidth(List<string> texts, int videoWidth)
    {
        var size = FontPixels(videoWidth);
        var text = string.Join(' ', texts);
        var widest = texts.Count == 0 ? 0 : texts.Max(t => TextFit.Width(t, Style.Font, size));
        return TextFit.Width(text, Style.Font, size) + (widest * 0.1) + (2 * Style.OutlineWidth * videoWidth / 910.0);
    }

    public IReadOnlyList<CaptionEvent> BuildEvents(Transcript transcript, int videoWidth = 1080)
    {
        var upper = Style.Name == "Klassik" ? settings.Uppercase : Style.Uppercase;
        string Show(string text) => upper ? text.ToUpperInvariant() : text;

        // Emoji and symbols the fonts cannot draw go; words that are nothing but that go completely.
        var words = transcript.Words
            .Select(w => w with { Text = TextFit.Drawable(w.Text) })
            .Where(w => w.Text.Length > 0)
            .ToList();
        var maxWidth = MaxLineWidth(videoWidth);
        var groups = Group(words, Math.Max(1, settings.WordsPerLine), g => LineWidth(g.Select(w => Show(w.Text)).ToList(), videoWidth), maxWidth);
        var events = new List<CaptionEvent>();
        foreach (var group in groups)
        {
            var texts = group.Select(w => Show(w.Text)).ToList();

            // A single word can still be too wide ("UNVERANTWORTLICHERWEISE"): shrink that line.
            var scale = TextFit.Scale(LineWidth(texts, videoWidth), maxWidth);
            for (var i = 0; i < group.Count; i++)
            {
                events.Add(new CaptionEvent(group[i].Start, group[i].End + HoldSeconds, texts, i) { Scale = scale });
            }
        }

        // No overlap: an event ends when the next one starts; small gaps are bridged.
        for (var k = 0; k < events.Count - 1; k++)
        {
            var next = events[k + 1].Start;
            if (events[k].End > next || next - events[k].End < BridgeGapSeconds)
            {
                events[k] = events[k] with { End = next };
            }
        }

        return events.Where(e => e.End > e.Start).ToList();
    }

    /// <summary>Splits words into groups of at most <paramref name="max"/>; a group also ends after . , ? ! …</summary>
    internal static List<List<Word>> Group(IReadOnlyList<Word> words, int max) => Group(words, max, null, double.MaxValue);

    /// <summary>
    /// Splits words into groups of at most <paramref name="max"/>. A group also ends after . , ? ! …, before a pause,
    /// and before a word that would make the line wider than <paramref name="maxWidth"/>.
    /// </summary>
    internal static List<List<Word>> Group(IReadOnlyList<Word> words, int max, Func<List<Word>, double>? width, double maxWidth)
    {
        var groups = new List<List<Word>>();
        var current = new List<Word>();
        foreach (var w in words)
        {
            if (current.Count > 0 && (w.Start - current[^1].End > PauseBreakSeconds || (width is not null && width([.. current, w]) > maxWidth)))
            {
                groups.Add(current);
                current = [];
            }

            current.Add(w);
            if (current.Count >= max || EndsPhrase(w.Text))
            {
                groups.Add(current);
                current = [];
            }
        }

        if (current.Count > 0)
        {
            groups.Add(current);
        }

        return groups;
    }

    private static bool EndsPhrase(string text) => text.Length > 0 && ".,?!…:;".Contains(text[^1], StringComparison.Ordinal);

    /// <summary>
    /// The title as a hook line: hashtags and "#shorts" go, long titles break into two lines (\N).
    /// Null when nothing is left.
    /// </summary>
    public static string? HookText(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !w.StartsWith('#')).ToList();
        if (words.Count == 0)
        {
            return null;
        }

        var text = string.Join(' ', words);
        if (text.Length <= 22 || words.Count < 3)
        {
            return text;
        }

        // break where both lines are about the same length
        var best = 1;
        var bestDiff = int.MaxValue;
        for (var i = 1; i < words.Count; i++)
        {
            var diff = Math.Abs(string.Join(' ', words.Take(i)).Length - string.Join(' ', words.Skip(i)).Length);
            if (diff < bestDiff)
            {
                (best, bestDiff) = (i, diff);
            }
        }

        return string.Join(' ', words.Take(best)) + "\\N" + string.Join(' ', words.Skip(best));
    }

    /// <summary>Mood of the clip (lustig, horror, spannend, wut, krass, ruhig) for the hook style "Automatisch".</summary>
    public string? HookMood { get; init; }

    public string BuildAss(Transcript transcript, int videoWidth, int videoHeight, double? verticalPosition = null, string? hook = null, TextPunch? punch = null)
    {
        var ci = CultureInfo.InvariantCulture;
        var style = Style;
        var hookStyle = CaptionStyles.HookFor(settings.HookStyle, HookMood);
        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine(ci, $"PlayResX: {videoWidth}");
        sb.AppendLine(ci, $"PlayResY: {videoHeight}");
        sb.AppendLine("WrapStyle: 2");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        var scale = videoWidth / 910.0;
        var fontSize = (int)Math.Round(settings.FontSize * scale * style.SizeFactor);
        sb.AppendLine(ci, $"Style: Cap,{style.Font},{fontSize},{Ass(style.Text)},{Ass(style.Text)},{Ass(style.Outline)},&H64000000,-1,0,0,0,100,100,0,0,1,{Math.Round(style.OutlineWidth * scale)},{Math.Round(style.Shadow * scale)},5,40,40,0,1");
        var hookSize = (int)Math.Round(settings.HookFontSize * scale * hookStyle.SizeFactor);
        sb.AppendLine(ci, $"Style: Hook,{hookStyle.Font},{hookSize},{Ass(hookStyle.Text)},{Ass(hookStyle.Text)},{Ass(hookStyle.Outline)},&H64000000,-1,{(hookStyle.Italic ? -1 : 0)},0,0,100,100,0,0,{(hookStyle.Box ? 3 : 1)},{Math.Round(hookStyle.OutlineWidth * scale)},{(hookStyle.Box ? 0 : 2)},5,40,40,0,1");
        sb.AppendLine(ci, $"Style: Punch,Impact,{(int)Math.Round(settings.FontSize * scale * 2.1)},&H00FFFFFF,&H00FFFFFF,&H00000000,&H64000000,-1,0,0,0,100,100,0,0,1,{Math.Round(9 * scale)},{Math.Round(4 * scale)},5,40,40,0,1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        var x = videoWidth / 2;
        var y = (int)Math.Round(videoHeight * (verticalPosition ?? settings.VerticalPosition));
        var highlight = ToAssColor(style.Highlight);
        var hookText = hook is null ? null : HookLines(hook, hookStyle, hookSize, scale, videoWidth);
        if (hookText is not null)
        {
            var hookY = (int)Math.Round(videoHeight * settings.HookVerticalPosition);
            sb.AppendLine(ci, $"Dialogue: 1,{FormatTime(0)},{FormatTime(settings.HookSeconds)},Hook,,0,0,0,,{{\\pos({x},{hookY})\\fad(0,250){hookText.Value.Fit}}}{hookText.Value.Text}");
        }

        var glow = style.Glow > 0 ? $"\\blur{style.Glow}" : "";
        var markerBorder = Math.Max(4, (int)Math.Round(fontSize * 0.16));
        foreach (var e in BuildEvents(transcript, videoWidth))
        {
            // Base look after every reset: the fit-to-width size and the glow.
            var fit = e.Scale < 1 ? string.Create(ci, $"\\fscx{Pct(e.Scale)}\\fscy{Pct(e.Scale)}") : "";
            var pop = Pct(1.1 * e.Scale);
            var small = Pct(1.08 * e.Scale);
            var reset = $"{{\\r{fit}{glow}}}";
            var keyword = style.Mode == CaptionMode.Keyword ? CaptionStyles.KeywordIndex(e.Words) : -1;
            var parts = e.Words.Select((w, i) =>
            {
                var spoken = i == e.HighlightIndex;
                return style.Mode switch
                {
                    CaptionMode.Spoken when spoken => $"{{\\c{highlight}\\fscx{pop}\\fscy{pop}}}{Escape(w)}{reset}",
                    CaptionMode.Keyword when i == keyword => $"{{\\c{highlight}{(spoken ? $"\\fscx{pop}\\fscy{pop}" : "")}}}{Escape(w)}{reset}",
                    CaptionMode.Keyword when spoken => $"{{\\fscx{small}\\fscy{small}}}{Escape(w)}{reset}",
                    CaptionMode.Marker when spoken => $"{{\\3c{highlight}\\bord{markerBorder}\\shad0}}{Escape(w)}{reset}",
                    _ => Escape(w),
                };
            });
            sb.AppendLine(ci, $"Dialogue: 0,{FormatTime(e.Start)},{FormatTime(e.End)},Cap,,0,0,0,,{{\\pos({x},{y}){fit}{glow}}}{string.Join(' ', parts)}");
        }

        var punchText = punch is null ? "" : TextFit.Drawable(punch.Text).ToUpperInvariant();
        if (punch is not null && punchText.Length > 0)
        {
            // Big word in the middle that pops in (grows from 60 % to 100 %) and fades out; long words are made smaller to fit.
            var py = (int)Math.Round(videoHeight * 0.5);
            var punchSize = settings.FontSize * scale * 2.1;
            var k = TextFit.Scale(TextFit.Width(punchText, "Impact", punchSize) + (18 * scale), videoWidth * 0.9);
            sb.AppendLine(ci, $"Dialogue: 2,{FormatTime(punch.Start)},{FormatTime(punch.End)},Punch,,0,0,0,,{{\\pos({x},{py})\\c{ToAssColor(style.Highlight == "#FFFFFF" ? "#FFE500" : style.Highlight)}\\fscx{Pct(0.6 * k)}\\fscy{Pct(0.6 * k)}\\t(0,150,\\fscx{Pct(1.05 * k)}\\fscy{Pct(1.05 * k)})\\t(150,250,\\fscx{Pct(k)}\\fscy{Pct(k)})\\fad(0,200)}}{Escape(punchText)}");
        }

        return sb.ToString();
    }

    private static int Pct(double factor) => (int)Math.Round(factor * 100);

    /// <summary>
    /// The hook as ASS text (lines joined by \N) plus a size override, so it never runs off the picture:
    /// the line break from <see cref="HookText"/> stays if it fits, otherwise the words are broken anew into up to
    /// three lines, and what is still too wide gets smaller. Null when nothing drawable is left.
    /// </summary>
    private static (string Text, string Fit)? HookLines(string hook, HookStyle hookStyle, int hookSize, double scale, int videoWidth)
    {
        var lines = hook.Split("\\N").Select(l => TextFit.Drawable(hookStyle.Uppercase ? l.ToUpperInvariant() : l)).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0)
        {
            return null;
        }

        var pad = 2 * hookStyle.OutlineWidth * scale;
        double Width(string line) => TextFit.Width(line, hookStyle.Font, hookSize) * (hookStyle.Italic ? 1.05 : 1.0) + pad;
        var maxWidth = videoWidth * 0.9;
        if (lines.Max(Width) > maxWidth)
        {
            lines = TextFit.Lines(lines.SelectMany(l => l.Split(' ')).ToList(), Width, maxWidth);
        }

        var k = TextFit.Scale(lines.Max(Width), maxWidth);
        var fit = k < 1 ? string.Create(CultureInfo.InvariantCulture, $"\\fscx{Pct(k)}\\fscy{Pct(k)}") : "";
        return (string.Join("\\N", lines.Select(Escape)), fit);
    }

    /// <summary>#RRGGBB as an ASS colour with full opacity (&amp;H00BBGGRR).</summary>
    private static string Ass(string hex) => "&H00" + ToAssColor(hex)[2..^1];

    internal static string FormatTime(double seconds)
    {
        // ASS uses centiseconds; round once so consecutive events share the exact same boundary.
        var cs = (long)Math.Round(Math.Max(0, seconds) * 100, MidpointRounding.AwayFromZero);
        var h = cs / 360000;
        var m = cs / 6000 % 60;
        var s = cs / 100 % 60;
        var c = cs % 100;
        return string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{s:00}.{c:00}");
    }

    /// <summary>#RRGGBB to ASS &amp;HBBGGRR&amp;.</summary>
    internal static string ToAssColor(string hex)
    {
        var h = hex.TrimStart('#');
        if (h.Length != 6)
        {
            throw new ArgumentException($"Farbe muss im Format #RRGGBB sein: {hex}");
        }

        return $"&H{h[4..6]}{h[2..4]}{h[0..2]}&".ToUpperInvariant();
    }

    private static string Escape(string text) => text.Replace("{", "(", StringComparison.Ordinal).Replace("}", ")", StringComparison.Ordinal).Replace("\\", "/", StringComparison.Ordinal);
}
