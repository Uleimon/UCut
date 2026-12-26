using System.Globalization;
using System.Text;

namespace UCut.Captions;

/// <summary>
/// Rough text widths for the caption fonts, so lines can be kept inside the 9:16 picture.
/// libass does not wrap our captions (they sit at a fixed \pos), so without this a long German word like
/// "UNVERANTWORTLICH" ran off both sides of the screen.
/// </summary>
public static class TextFit
{
    // Advance widths of Arial Black in 1/1000 em (bold, the widest caption font). Other fonts are scaled from it.
    private const string Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private static readonly int[] UpperWidths = [778, 778, 778, 778, 722, 667, 833, 833, 389, 667, 833, 667, 944, 833, 833, 722, 833, 778, 722, 722, 833, 778, 1000, 778, 778, 722];
    private const string Lower = "abcdefghijklmnopqrstuvwxyz";
    private static readonly int[] LowerWidths = [667, 667, 667, 667, 667, 389, 667, 667, 333, 333, 667, 333, 1000, 667, 667, 667, 667, 444, 611, 444, 667, 611, 944, 667, 611, 556];

    /// <summary>How wide a font runs compared with Arial Black.</summary>
    internal static double FontFactor(string font) => font.ToLowerInvariant() switch
    {
        var f when f.Contains("impact", StringComparison.Ordinal) => 0.70,
        var f when f.Contains("black", StringComparison.Ordinal) => 1.0,
        var f when f.Contains("comic", StringComparison.Ordinal) => 0.88,
        var f when f.Contains("georgia", StringComparison.Ordinal) => 0.90,
        _ => 0.88, // Arial bold and other sans fonts
    };

    /// <summary>Estimated width of <paramref name="text"/> in pixels at <paramref name="fontSize"/>.</summary>
    public static double Width(string text, string font, double fontSize)
    {
        var units = 0.0;
        foreach (var raw in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(raw) == UnicodeCategory.NonSpacingMark)
            {
                continue; // the dots of ä ö ü
            }

            var c = raw;
            int i;
            if ((i = Upper.IndexOf(c, StringComparison.Ordinal)) >= 0)
            {
                units += UpperWidths[i];
            }
            else if ((i = Lower.IndexOf(c, StringComparison.Ordinal)) >= 0)
            {
                units += LowerWidths[i];
            }
            else if (c == ' ')
            {
                units += 333;
            }
            else if (char.IsDigit(c) || c == 'ß')
            {
                units += 667;
            }
            else if (".,:;!'|".Contains(c, StringComparison.Ordinal))
            {
                units += 333;
            }
            else
            {
                units += char.IsLetter(c) ? 778 : 556;
            }
        }

        return units / 1000.0 * fontSize * FontFactor(font);
    }

    /// <summary>Scale (at most 1) that makes a line of <paramref name="width"/> pixels fit into <paramref name="maxWidth"/>.</summary>
    public static double Scale(double width, double maxWidth) => width <= maxWidth || width <= 0 ? 1.0 : maxWidth / width;

    /// <summary>
    /// Splits <paramref name="words"/> into 1 to 3 lines so the widest line is as narrow as possible,
    /// using the fewest lines that fit into <paramref name="maxWidth"/>.
    /// </summary>
    public static List<string> Lines(IReadOnlyList<string> words, Func<string, double> width, double maxWidth)
    {
        if (words.Count == 0)
        {
            return [];
        }

        List<string> best = [string.Join(' ', words)];
        var bestWidth = width(best[0]);
        if (bestWidth <= maxWidth)
        {
            return best;
        }

        for (var lines = 2; lines <= Math.Min(3, words.Count); lines++)
        {
            foreach (var split in Splits(words.Count, lines))
            {
                var candidate = new List<string>();
                var from = 0;
                foreach (var to in split.Append(words.Count))
                {
                    candidate.Add(string.Join(' ', words.Skip(from).Take(to - from)));
                    from = to;
                }

                var widest = candidate.Max(width);
                if (widest < bestWidth - 0.5)
                {
                    (best, bestWidth) = (candidate, widest);
                }
            }

            if (bestWidth <= maxWidth)
            {
                break;
            }
        }

        return best;
    }

    private static IEnumerable<int[]> Splits(int count, int lines)
    {
        if (lines == 2)
        {
            for (var a = 1; a < count; a++)
            {
                yield return [a];
            }
        }
        else
        {
            for (var a = 1; a < count - 1; a++)
            {
                for (var b = a + 1; b < count; b++)
                {
                    yield return [a, b];
                }
            }
        }
    }

    /// <summary>
    /// Removes characters the caption fonts cannot draw (emoji, pictographs, joiners); libass shows them as empty boxes.
    /// </summary>
    public static string Drawable(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            var cat = Rune.GetUnicodeCategory(rune);
            if (v > 0xFFFF || (cat == UnicodeCategory.OtherSymbol && v >= 0x2190) || cat == UnicodeCategory.Format || (v >= 0xFE00 && v <= 0xFE0F) || v == 0x20E3)
            {
                continue;
            }

            sb.Append(rune.ToString());
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Drops halves of emoji (lone surrogates). Whisper tokens and cut-off texts can hold them, and writing such a
    /// string as UTF-8 throws (Ulei's "Unable to translate Unicode character \uD83C").</summary>
    public static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c).Append(text[++i]);
                }

                continue;
            }

            if (!char.IsLowSurrogate(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>At most <paramref name="max"/> characters without cutting an emoji in half.</summary>
    public static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var n = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..n];
    }
}
