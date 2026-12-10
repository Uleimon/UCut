using System.Text.RegularExpressions;
using UCut.Captions;
using UCut.Settings;
using UCut.Transcription;

namespace UCut.Tests;

public class CaptionFitTests
{
    private static List<string> CapLines(string ass) => ass.Split('\n').Where(l => l.StartsWith("Dialogue: 0,", StringComparison.Ordinal)).ToList();

    [Fact]
    public void Lange_Woerter_bekommen_eine_eigene_Zeile()
    {
        var t = new Transcript([new Word("das", 0, 0.3), new Word("war", 0.3, 0.6), new Word("unverantwortlich", 0.6, 1.4)]);
        var events = new CaptionBuilder(new CaptionSettings()).BuildEvents(t, 1080);
        Assert.Equal(["DAS", "WAR"], events[0].Words);
        Assert.Equal(["UNVERANTWORTLICH"], events[2].Words);
    }

    [Fact]
    public void Zu_breites_Einzelwort_wird_kleiner_statt_aus_dem_Bild_zu_laufen()
    {
        var t = new Transcript([new Word("Donaudampfschifffahrtsgesellschaft", 0, 1)]);
        var b = new CaptionBuilder(new CaptionSettings());
        var e = b.BuildEvents(t, 1080).Single();
        Assert.True(e.Scale < 0.7);
        var line = CapLines(b.BuildAss(t, 1080, 1920)).Single();
        Assert.Matches(@"\\pos\(540,\d+\)\\fscx\d+\\fscy\d+", line);
        Assert.Contains(@"{\r\fscx", line, StringComparison.Ordinal); // size stays small after the highlight
    }

    [Fact]
    public void Kurze_Zeilen_bleiben_unveraendert()
    {
        var t = new Transcript([new Word("ich", 0, 0.3), new Word("bin", 0.3, 0.6), new Word("da", 0.6, 0.9)]);
        var e = new CaptionBuilder(new CaptionSettings()).BuildEvents(t, 1080);
        Assert.All(e, x => Assert.Equal(1.0, x.Scale));
        Assert.Equal(3, e[0].Words.Count);
    }

    [Fact]
    public void Lange_Pause_beginnt_neue_Zeile()
    {
        var t = new Transcript([new Word("hallo", 0, 0.4), new Word("du", 3.0, 3.3)]);
        var e = new CaptionBuilder(new CaptionSettings()).BuildEvents(t, 1080);
        Assert.Equal(["HALLO"], e[0].Words);
        Assert.Equal(["DU"], e[1].Words);
    }

    [Fact]
    public void Emojis_verschwinden_aus_Untertiteln_und_Hook()
    {
        var t = new Transcript([new Word("😂", 0, 0.3), new Word("krass🔥", 0.3, 0.6)]);
        var b = new CaptionBuilder(new CaptionSettings());
        var e = b.BuildEvents(t, 1080);
        Assert.Equal(["KRASS"], e.Single().Words);
        var ass = b.BuildAss(t, 1080, 1920, hook: "Das war knapp 😱");
        Assert.DoesNotContain("😱", ass, StringComparison.Ordinal);
        Assert.Contains("Das war knapp", ass, StringComparison.Ordinal);
        Assert.Equal("Grad 30°", TextFit.Drawable("Grad 30°"));
    }

    [Theory]
    [InlineData("Automatisch", "krass")]
    [InlineData("Statement", null)]
    [InlineData("Horror", null)]
    public void Langer_Hook_passt_ins_Bild(string style, string? mood)
    {
        var settings = new CaptionSettings { HookStyle = style };
        var hook = CaptionBuilder.HookText("Er hat wirklich gedacht dass ich ihn nicht sehe")!;
        var ass = new CaptionBuilder(settings) { HookMood = mood }.BuildAss(new Transcript([]), 1080, 1920, hook: hook);
        var line = ass.Split('\n').Single(l => l.StartsWith("Dialogue: 1,", StringComparison.Ordinal)).Trim();
        var text = line[(line.LastIndexOf('}') + 1)..];
        var hs = CaptionStyles.HookFor(style, mood);
        var size = settings.HookFontSize * (1080 / 910.0) * hs.SizeFactor;
        var m = Regex.Match(line, @"\\fscx(\d+)");
        var k = m.Success ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) / 100.0 : 1.0;
        foreach (var l in text.Split(@"\N"))
        {
            Assert.True(TextFit.Width(l, hs.Font, size) * k <= 1080 * 0.9, $"{style}: '{l}' zu breit");
        }
    }

    [Fact]
    public void Langes_Punch_Wort_wird_kleiner()
    {
        var b = new CaptionBuilder(new CaptionSettings());
        var ass = b.BuildAss(new Transcript([]), 1080, 1920, punch: new TextPunch(1, 2, "UNGLAUBLICHERWEISE"));
        var line = ass.Split('\n').Single(l => l.StartsWith("Dialogue: 2,", StringComparison.Ordinal));
        var final = Regex.Matches(line, @"\\fscx(\d+)").Last().Groups[1].Value;
        Assert.True(int.Parse(final, System.Globalization.CultureInfo.InvariantCulture) < 100);
    }

    [Fact]
    public void Zeilen_werden_ausgewogen_umgebrochen()
    {
        var lines = TextFit.Lines(["eins", "zwei", "drei", "vier"], s => s.Length * 10, 100);
        Assert.Equal(["eins zwei", "drei vier"], lines);
    }
}

public class WhisperCleanupTests
{
    private static readonly string[] OhMeinGott = ["oh", "mein", "Gott"];

    private static List<Word> W(params string[] texts) => texts.Select((t, i) => new Word(t, i, i + 0.5)).ToList();

    [Fact]
    public void ZDF_Untertitel_Halluzination_wird_entfernt()
    {
        var words = W("Okay", "los", "geht's.", "Untertitel", "im", "Auftrag", "des", "ZDF", "für", "funk,", "2017");
        Assert.Equal(["Okay", "los", "geht's."], WhisperTranscriber.RemoveHallucinations(words).Select(w => w.Text));
        Assert.Empty(WhisperTranscriber.RemoveHallucinations(W("Untertitelung", "des", "ZDF,", "2020")));
        Assert.Empty(WhisperTranscriber.RemoveHallucinations(W("Untertitel", "der", "Amara.org-Community")));
    }

    [Fact]
    public void Normales_Reden_ueber_Untertitel_bleibt()
    {
        var words = W("mach", "mal", "die", "Untertitel", "größer");
        Assert.Equal(5, WhisperTranscriber.RemoveHallucinations(words).Count);
    }

    [Fact]
    public void Endlos_Wiederholung_wird_gekuerzt()
    {
        var words = W("ja", "ja", "ja", "ja", "ja", "ja", "ja", "ja", "ja", "weiter");
        Assert.Equal(["ja", "ja", "ja", "weiter"], WhisperTranscriber.CutRepeats(words).Select(w => w.Text));
        var phrase = W(Enumerable.Range(0, 21).Select(i => OhMeinGott[i % 3]).Append("ende").ToArray());
        Assert.Equal(10, WhisperTranscriber.CutRepeats(phrase).Count);
        var normal = W("nein", "nein", "nein", "nein");
        Assert.Equal(4, WhisperTranscriber.CutRepeats(normal).Count);
    }
}
