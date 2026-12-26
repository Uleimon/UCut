namespace UCut.Captions;

/// <summary>How the words of a caption line are coloured.</summary>
public enum CaptionMode
{
    /// <summary>The word being spoken gets the highlight colour and pops a little.</summary>
    Spoken,

    /// <summary>The most important word of the line gets the highlight colour (the spoken word only pops).</summary>
    Keyword,

    /// <summary>The spoken word gets a coloured marker box behind it.</summary>
    Marker,

    /// <summary>All words in one colour, no highlight.</summary>
    Plain,
}

/// <summary>A ready-made caption look. Colours as #RRGGBB.</summary>
public sealed record CaptionStyle(
    string Name,
    string Font,
    string Text,
    string Highlight,
    string Outline,
    int OutlineWidth,
    int Shadow,
    CaptionMode Mode,
    bool Uppercase = true,
    int Glow = 0,
    double SizeFactor = 1.0);

/// <summary>A ready-made look for the hook line at the top.</summary>
public sealed record HookStyle(string Name, string Font, string Text, string Outline, int OutlineWidth, bool Box, bool Italic = false, double SizeFactor = 1.0, bool Uppercase = false);

public static class CaptionStyles
{
    public static readonly IReadOnlyList<CaptionStyle> All =
    [
        new("Klassik", "Arial Black", "#FFFFFF", "#FFE500", "#000000", 6, 3, CaptionMode.Spoken),
        new("Schlüsselwort Grün", "Arial Black", "#FFFFFF", "#39FF14", "#000000", 6, 2, CaptionMode.Keyword),
        new("Schlüsselwort Rot", "Arial Black", "#FFFFFF", "#FF2D2D", "#000000", 6, 2, CaptionMode.Keyword),
        new("Karaoke", "Arial Black", "#FFFFFF", "#00E5FF", "#000000", 6, 2, CaptionMode.Spoken),
        new("Marker", "Arial Black", "#FFFFFF", "#8E44FF", "#000000", 4, 0, CaptionMode.Marker),
        new("Neon", "Arial Black", "#FFFFFF", "#FF4FD8", "#B000FF", 3, 0, CaptionMode.Spoken, Glow: 6),
        new("Gold", "Arial Black", "#FFD54A", "#FFFFFF", "#5A3A00", 6, 2, CaptionMode.Spoken),
        new("Comic", "Comic Sans MS", "#FFFFFF", "#FFB300", "#000000", 7, 3, CaptionMode.Keyword, SizeFactor: 1.05),
        new("Feuer", "Impact", "#FFFFFF", "#FF6A00", "#3A0000", 6, 3, CaptionMode.Spoken, SizeFactor: 1.1),
        new("Eis", "Arial Black", "#E8FBFF", "#7FDBFF", "#003049", 6, 2, CaptionMode.Spoken),
        new("Minimal", "Arial", "#FFFFFF", "#FFFFFF", "#000000", 3, 1, CaptionMode.Plain, Uppercase: false, SizeFactor: 0.9),
    ];

    public static readonly IReadOnlyList<HookStyle> Hooks =
    [
        new("Automatisch", "Arial Black", "#111111", "#FFFFFF", 14, true),
        new("Klassik", "Arial", "#FFFFFF", "#000000", 5, false),
        new("Box weiß", "Arial Black", "#111111", "#FFFFFF", 14, true),
        new("Box pink", "Arial Black", "#FFFFFF", "#FF2E88", 14, true),
        new("Statement", "Impact", "#FFFFFF", "#000000", 6, false, SizeFactor: 1.35, Uppercase: true),
        new("Editorial", "Georgia", "#FFF3C4", "#000000", 3, false, Italic: true, SizeFactor: 1.2),
        new("Horror", "Impact", "#FF2A2A", "#000000", 7, false, SizeFactor: 1.3, Uppercase: true),
        new("Rage", "Impact", "#FFFFFF", "#D90000", 14, true, SizeFactor: 1.15, Uppercase: true),
    ];

    /// <summary>Moods Claude can name for a clip.</summary>
    public static readonly IReadOnlyList<string> Moods = ["lustig", "horror", "spannend", "wut", "krass", "ruhig"];

    /// <summary>
    /// "Automatisch": the hook design follows the clip's mood (horror = red Impact, funny = pink box, story = editorial,
    /// rage = red box, crazy moment = statement, else white box). Any other name is used as it is.
    /// </summary>
    public static HookStyle HookFor(string? styleName, string? mood)
    {
        if (!string.Equals(styleName, "Automatisch", StringComparison.OrdinalIgnoreCase))
        {
            return FindHook(styleName);
        }

        return FindHook(mood?.ToLowerInvariant() switch
        {
            "horror" => "Horror",
            "lustig" => "Box pink",
            "spannend" => "Editorial",
            "wut" => "Rage",
            "krass" => "Statement",
            _ => "Box weiß",
        });
    }

    public static CaptionStyle Find(string? name) => All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static HookStyle FindHook(string? name) => Hooks.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) ?? Hooks[0];

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "der", "die", "das", "den", "dem", "des", "ein", "eine", "einen", "einem", "einer", "und", "oder", "aber", "ich", "du", "er", "sie", "es",
        "wir", "ihr", "mich", "dich", "mir", "dir", "ist", "bin", "bist", "sind", "war", "hab", "habe", "hat", "haben", "so", "ja", "nein", "nicht",
        "auch", "noch", "mal", "doch", "schon", "nur", "wie", "was", "wer", "wo", "da", "dann", "jetzt", "hier", "in", "im", "an", "am", "auf", "aus",
        "mit", "von", "vom", "zu", "zum", "zur", "für", "bei", "nach", "über", "um", "dass", "wenn", "weil", "the", "a", "and", "to", "of", "is", "it",
        "ok", "okay", "äh", "ähm", "halt", "eben", "kann", "will", "soll", "muss", "gibt", "geht", "man", "sich", "sein", "seine", "mein", "dein",
    };

    /// <summary>The most important word of a caption line: the longest word that is not a filler word (the last one on a tie), or -1 when the line has only filler words.</summary>
    public static int KeywordIndex(IReadOnlyList<string> words)
    {
        var best = -1;
        var bestLength = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var clean = new string(words[i].Where(char.IsLetterOrDigit).ToArray());
            if (clean.Length == 0 || StopWords.Contains(clean))
            {
                continue;
            }

            if (clean.Length >= bestLength)
            {
                (best, bestLength) = (i, clean.Length);
            }
        }

        return best;
    }
}
