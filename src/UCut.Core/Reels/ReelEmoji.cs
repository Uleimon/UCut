using System.Globalization;
using System.Text;

namespace UCut.Reels;

/// <summary>
/// The five hook emojis drawn in colour by UClip itself (ASS vector shapes): libass only draws emoji fonts in one colour.
/// Each shape is drawn in a box from -50 to 50 around the point it is placed at.
/// </summary>
public static class ReelEmoji
{
    private const double K = 0.5523; // bezier circle

    internal static string Ellipse(double cx, double cy, double rx, double ry)
    {
        string P(double x, double y) => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(x)} {Math.Round(y)}");
        return $"m {P(cx, cy - ry)} b {P(cx + (K * rx), cy - ry)} {P(cx + rx, cy - (K * ry))} {P(cx + rx, cy)} " +
               $"b {P(cx + rx, cy + (K * ry))} {P(cx + (K * rx), cy + ry)} {P(cx, cy + ry)} " +
               $"b {P(cx - (K * rx), cy + ry)} {P(cx - rx, cy + (K * ry))} {P(cx - rx, cy)} " +
               $"b {P(cx - rx, cy - (K * ry))} {P(cx - (K * rx), cy - ry)} {P(cx, cy - ry)}";
    }

    private static string Circle(double cx, double cy, double r) => Ellipse(cx, cy, r, r);

    private const string Yellow = "#FFC83D";
    private const string Rim = "#E0941A";
    private const string Brown = "#5A3415";

    private static readonly (string Color, string Shape)[] Face = [(Rim, Circle(0, 0, 49)), (Yellow, Circle(0, 0, 45))];

    /// <summary>Layers (colour, drawing) of an emoji, back to front; empty for an unknown one.</summary>
    public static IReadOnlyList<(string Color, string Shape)> Layers(string emoji) => emoji switch
    {
        "😭" =>
        [
            .. Face,
            (Brown, "m -30 -14 l -6 -14 l -6 -8 l -30 -8"),
            (Brown, "m 6 -14 l 30 -14 l 30 -8 l 6 -8"),
            (Brown, Ellipse(0, 18, 18, 15)),
            ("#E8505B", Ellipse(0, 27, 10, 5)),
            ("#4FB3FF", "m -30 -6 l -18 -6 l -22 48 l -36 48"),
            ("#4FB3FF", "m 18 -6 l 30 -6 l 36 48 l 22 48"),
        ],
        "🫣" =>
        [
            .. Face,
            (Brown, Ellipse(-16, -14, 5, 7)),
            (Brown, Ellipse(16, -14, 5, 7)),
            ("#E69A2E", Ellipse(-22, 20, 18, 24)),
            ("#E69A2E", Ellipse(22, 20, 18, 24)),
            ("#F7B548", Ellipse(-22, 18, 14, 20)),
            ("#F7B548", Ellipse(22, 18, 14, 20)),
        ],
        "🤡" =>
        [
            ("#FF4D2E", Circle(-38, -28, 17)),
            ("#FF4D2E", Circle(38, -28, 17)),
            ("#C9C9C9", Circle(0, 0, 47)),
            ("#F7F7F7", Circle(0, 0, 44)),
            ("#3A7BFF", Ellipse(-17, -12, 6, 10)),
            ("#3A7BFF", Ellipse(17, -12, 6, 10)),
            ("#E8202E", Ellipse(0, 25, 24, 12)),
            ("#F7F7F7", Ellipse(0, 19, 22, 8)),
            ("#E8202E", Circle(0, 4, 10)),
        ],
        "🔥" =>
        [
            ("#FF5A00", "m 0 -50 b 20 -22 46 -6 40 22 b 36 42 18 50 0 50 b -18 50 -36 42 -40 22 b -44 2 -26 -10 -18 -32 b -8 -18 -4 -10 0 -50"),
            ("#FF9A1F", "m 0 -26 b 14 -6 32 6 28 26 b 26 42 12 48 0 48 b -12 48 -26 42 -28 26 b -30 10 -16 2 -10 -12 b -4 -2 -2 2 0 -26"),
            ("#FFE05A", "m 0 4 b 10 16 18 22 16 34 b 14 44 8 48 0 48 b -8 48 -14 44 -16 34 b -18 24 -8 18 -4 10 b -2 14 -1 14 0 4"),
        ],
        "💀" =>
        [
            ("#BDBDBD", Circle(0, -8, 43)),
            ("#BDBDBD", "m -24 16 l 24 16 l 22 48 l -22 48"),
            ("#EFEFEF", Circle(0, -8, 40)),
            ("#EFEFEF", "m -21 18 l 21 18 l 19 45 l -19 45"),
            ("#2B2B2B", Ellipse(-16, -6, 12, 13)),
            ("#2B2B2B", Ellipse(16, -6, 12, 13)),
            ("#2B2B2B", "m 0 8 l 6 20 l -6 20"),
            ("#2B2B2B", "m -11 31 l -8 31 l -8 44 l -11 44"),
            ("#2B2B2B", "m -2 31 l 1 31 l 1 44 l -2 44"),
            ("#2B2B2B", "m 7 31 l 10 31 l 10 44 l 7 44"),
        ],
        _ => [],
    };

    public static bool CanDraw(string emoji) => Layers(emoji).Count > 0;

    /// <summary>ASS lines that draw the emoji centred at (x, y), <paramref name="size"/> pixels tall, from start to end.</summary>
    public static string Dialogues(string emoji, double x, double y, double size, string start, string end, int layer, string extraTags = "")
    {
        var ci = CultureInfo.InvariantCulture;
        var scale = (int)Math.Round(size);
        var sb = new StringBuilder();
        var i = 0;
        foreach (var (color, shape) in Layers(emoji))
        {
            var c = UCut.Captions.CaptionBuilder.ToAssColor(color);
            sb.AppendLine(ci, $"Dialogue: {layer + i},{start},{end},Emoji,,0,0,0,,{{\\an7\\pos({Math.Round(x)},{Math.Round(y)})\\fscx{scale}\\fscy{scale}\\bord0\\shad0\\1c{c}{extraTags}\\p1}}{shape}{{\\p0}}");
            i++;
        }

        return sb.ToString();
    }
}
