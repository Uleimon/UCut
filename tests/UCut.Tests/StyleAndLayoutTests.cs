using UCut.Analysis;
using UCut.Editing;
using UCut.Settings;

namespace UCut.Tests;

public class StyleAndLayoutTests
{
    private static RenderJob Job(LayoutPlan? layout) =>
        new("in.mp4", "out.mp4", new CutPlan(0, 20, null), 1080, 1920, null, "logo.png", new LogoSettings(), null, Layout: layout);

    [Theory]
    [InlineData(ClipLayout.CamOnly, "boxblur")]
    [InlineData(ClipLayout.GameOnly, "force_original_aspect_ratio=increase")]
    [InlineData(ClipLayout.CamCorner, "pad=")]
    public void Bildaufteilung_ohne_Logo(ClipLayout layout, string expected)
    {
        var args = RenderCommand.Build(Job(new LayoutPlan(layout, 0.331, (0.58, 0.7))));
        var graph = args[args.IndexOf("-filter_complex") + 1];
        Assert.Contains(expected, graph, StringComparison.Ordinal);
        Assert.DoesNotContain("[logo]", graph, StringComparison.Ordinal);
        Assert.DoesNotContain("logo.png", args);
    }

    [Fact]
    public void Standard_behaelt_das_Logo()
    {
        var args = RenderCommand.Build(Job(new LayoutPlan(ClipLayout.Standard, 0.331, null)));
        Assert.Contains("logo.png", args);
        Assert.DoesNotContain("[vlay]", args[args.IndexOf("-filter_complex") + 1], StringComparison.Ordinal);
    }

    [Fact]
    public void Reaktions_Zoom_und_Bildaufteilung_nutzen_eigene_Namen()
    {
        var job = Job(new LayoutPlan(ClipLayout.GameOnly, 0.331, null)) with
        {
            Reaction = new ReactionPlan(10, 9.6, 12.6, 0.331),
            Audio = new AudioPlan(null, 18, true, false, ["Audio 1"]),
        };
        var graph = RenderCommand.Build(job)[RenderCommand.Build(job).IndexOf("-filter_complex") + 1];
        var outputs = System.Text.RegularExpressions.Regex.Matches(graph, @"\[(\w+)\](?=;|$)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(outputs.Count, outputs.Distinct().Count());
    }

    [Fact]
    public void Intro_und_Outro_werden_mit_allen_Tonspuren_angehaengt()
    {
        var args = IntroOutro.Build("clip.mp4", 1080, 1920, 60, 3,
            new ClipPart("intro.mp4", false, true, 2), new ClipPart("outro.png", true, false, IntroOutro.PictureSeconds), "out.mp4");
        var graph = args[args.IndexOf("-filter_complex") + 1];
        Assert.Contains("concat=n=3:v=1:a=3", graph, StringComparison.Ordinal);
        Assert.Contains("[0:a:0]", graph, StringComparison.Ordinal);   // intro sound on the mix track
        Assert.Contains("[1:a:2]", graph, StringComparison.Ordinal);   // all clip tracks
        Assert.Contains("-loop", args);
        Assert.Contains("fps=60", graph, StringComparison.Ordinal);
        Assert.Equal(4, args.Count(a => a.StartsWith("[aout", StringComparison.Ordinal) || a == "[vout]"));
    }

    [Fact]
    public void Nur_Outro()
    {
        var args = IntroOutro.Build("clip.mp4", 1080, 1920, 30, 1, null, new ClipPart("o.png", true, false, 1.5), "out.mp4");
        Assert.Equal("clip.mp4", args[args.IndexOf("-i") + 1]);
        Assert.Contains("concat=n=2:v=1:a=1", args[args.IndexOf("-filter_complex") + 1], StringComparison.Ordinal);
    }

    [Fact]
    public void Momente_ueberlappen_nicht_und_starke_zuerst()
    {
        var raw = new[]
        {
            new Moment(100, 0, 0, 2, "Lachen"), new Moment(103, 0, 0, 2, "deutlich lauter"),   // one strong moment
            new Moment(110, 0, 0, 1, "Lachen"),                                              // too close, overlaps
            new Moment(500, 0, 0, 1, "Lachen"),
            new Moment(10, 0, 0, 1.5, "Lachen"),
        };
        var picked = MomentFinder.Pick(raw, 600, 2);
        Assert.Equal(2, picked.Count);
        Assert.Equal(0, picked[0].Start); // the one at 10 s (score 1.5) beats 500 s; in video order
        Assert.Equal(75, picked[1].Start);
        Assert.Equal(108, picked[1].End);
        Assert.Contains("+", picked[1].Why, StringComparison.Ordinal);
    }

    [Fact]
    public void Lautes_Stueck_wird_als_Moment_erkannt()
    {
        const int rate = 8000;
        var pcm = new short[rate * 60];
        var rnd = new Random(1);
        for (var i = 0; i < pcm.Length; i++)
        {
            var loud = i >= rate * 30 && i < rate * 31;
            pcm[i] = (short)rnd.Next(loud ? -20000 : -600, loud ? 20000 : 600);
        }

        var found = MomentFinder.Scan(pcm, rate, 1000);
        Assert.Contains(found, m => m.Peak is > 1029 and < 1032);
    }

    [Fact]
    public void Claude_Auswahl_wird_gelesen()
    {
        var picks = ClaudeMomentPicker.ParsePicks("""{"picks":[{"id":2,"reason":"Schreck"},{"id":9,"reason":"gibt es nicht"},{"id":2,"reason":"doppelt"}]}""", 3);
        Assert.Equal([(2, "Schreck")], picks);
    }
}

public class JobClockTests
{
    [Fact]
    public void Restzeit_aus_den_fertigen_Clips()
    {
        var t = UCut.App.JobClock.Text(TimeSpan.FromMinutes(10), 4, 10);
        Assert.StartsWith("läuft seit 10:00 · noch etwa 15 Min.", t, StringComparison.Ordinal);
        Assert.Contains("Restzeit kommt", UCut.App.JobClock.Text(TimeSpan.FromSeconds(20), 0, 5), StringComparison.Ordinal);
        Assert.Equal("läuft seit 1:02:05", UCut.App.JobClock.Text(new TimeSpan(1, 2, 5), 0, 0));
        Assert.Equal("2 Std. 10 Min.", UCut.App.JobClock.Rough(TimeSpan.FromMinutes(131)));
    }
}

public class ScreenHookTests
{
    [Theory]
    [InlineData("Ich kann nicht mehr 😂", null)]
    [InlineData("ich lag am Boden", null)]
    [InlineData("", null)]
    [InlineData("Da stand plötzlich jemand hinter mir 😨", "Da stand plötzlich jemand hinter mir 😨")]
    public void Leere_Reaktions_Hooks_fliegen_raus(string hook, string? expected) =>
        Assert.Equal(expected, UCut.Analysis.ClaudeClipWriter.CleanHook(hook));

    [Fact]
    public void Hook_kommt_aus_der_Antwort()
    {
        var t = UCut.Analysis.ClaudeClipWriter.Parse("""{"funniness":3,"funniness_reason":"r","title":"T","screen_hook":"Wie ich fast gefeuert wurde","tiktok_caption":"c","youtube_title":"y","youtube_description":"d","hashtags":["#a"]}""");
        Assert.Equal("Wie ich fast gefeuert wurde", t.ScreenHook);
    }
}
