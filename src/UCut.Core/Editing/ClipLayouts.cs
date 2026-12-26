using System.Globalization;

namespace UCut.Editing;

/// <summary>How the upright clip (cam strip at the top, game below) is laid out.</summary>
public enum ClipLayout
{
    /// <summary>As recorded: cam on top, game below, logo under the cam.</summary>
    Standard,

    /// <summary>Only the cam, big, the face in the middle (talking, reactions).</summary>
    CamOnly,

    /// <summary>Only the game, filling the picture (gameplay without the cam).</summary>
    GameOnly,

    /// <summary>The game fills the picture, the cam small in the top left corner.</summary>
    CamCorner,
}

public static class ClipLayouts
{
    public static readonly IReadOnlyList<(ClipLayout Layout, string Name)> Names =
    [
        (ClipLayout.Standard, "Cam oben, Spiel unten (wie aufgenommen)"),
        (ClipLayout.CamOnly, "Nur Cam (groß, Gesicht in der Mitte)"),
        (ClipLayout.GameOnly, "Nur Spiel (bildfüllend)"),
        (ClipLayout.CamCorner, "Spiel bildfüllend, Cam klein in der Ecke"),
    ];

    public static string NameOf(ClipLayout layout) => Names.First(n => n.Layout == layout).Name;

    /// <summary>
    /// Filter that turns the upright picture (cam strip 0..<paramref name="camEdge"/> of the height, game below) into the layout.
    /// <paramref name="gameTop"/> = where the game picture starts (below name plate and logo). Null for Standard.
    /// </summary>
    public static string? Filter(ClipLayout layout, string source, string output, int width, int height, double camEdge, (double X, double Y)? face, double gameTop = 0)
    {
        var ci = CultureInfo.InvariantCulture;
        var e = camEdge.ToString("0.####", ci);
        var g = Math.Clamp(Math.Max(gameTop, camEdge), 0, 0.8).ToString("0.####", ci);
        var game = $"crop=w=iw:h='trunc(ih*(1-{g})/2)*2':x=0:y='trunc(ih*{g})',scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height},setsar=1";
        switch (layout)
        {
            case ClipLayout.CamOnly:
                return ReactionZoom.CamFill(source, output, width, height, camEdge, face, "l");
            case ClipLayout.GameOnly:
                return $"{source}{game}{output}";
            case ClipLayout.CamCorner:
                var camWidth = (int)Math.Round(width * 0.42 / 2) * 2;
                var border = Math.Max(2, width / 270) * 2;
                var x = (int)Math.Round(width * 0.04);
                var y = (int)Math.Round(height * 0.09);
                return $"{source}split=2[lg][lc];[lg]{game}[lgame];"
                       + $"[lc]crop=w=iw:h='trunc(ih*{e}/2)*2':x=0:y=0,scale={camWidth}:-2,pad=iw+{border}:ih+{border}:{border / 2}:{border / 2}:white[lcam];"
                       + $"[lgame][lcam]overlay={x}:{y},setsar=1{output}";
            default:
                return null;
        }
    }
}
