using UCut.Analysis;
using UCut.Highlights;
using UCut.Media;
using UCut.Transcription;

namespace UCut.Tests;

public class HighlightTests
{
    private static List<Word> Talk(double start, params string[] words) =>
        words.Select((w, i) => new Word(w, start + (i * 0.4), start + (i * 0.4) + 0.35)).ToList();

    private static readonly List<Word> Words =
    [
        .. Talk(30, "okay", "wir", "gehen", "da", "jetzt", "rein"),
        .. Talk(200, "was", "war", "das", "denn", "bitte!"),
        .. Talk(600, "ja"),
        .. Talk(900, "nein", "nein", "lauf", "lauf", "der", "ist", "direkt", "hinter", "uns!"),
    ];

    [Fact]
    public void Szenen_entstehen_aus_Reden_und_lauten_Stellen()
    {
        var moments = new List<Moment> { new(902, 0, 0, 3, "Lachen"), new(450, 0, 0, 2, "deutlich lauter") };
        var scenes = HighlightPlanner.Scenes(Words, moments, 1200);
        Assert.Equal(5, scenes.Count);
        Assert.Contains(scenes, s => s.Text == "" && s.Start < 450 && s.End > 450);
        var scary = scenes.Single(s => s.Text.StartsWith("nein", StringComparison.Ordinal));
        Assert.Contains("Lachen", scary.Why, StringComparison.Ordinal);
        Assert.True(scary.Score > scenes.Single(s => s.Text == "ja").Score);
    }

    [Fact]
    public void Plan_haelt_die_Laenge_und_wechselt_Zeitraffer_und_normal()
    {
        var scenes = HighlightPlanner.Scenes(Words, [new(902, 0, 0, 3, "Lachen")], 1200);
        var plan = HighlightPlanner.Plan(scenes, Words, 1200, 12);
        Assert.InRange(plan.Seconds, 3, 13);
        Assert.True(plan.Parts[0].Fast);                        // start: game in time-lapse
        for (var i = 1; i < plan.Parts.Count; i++)
        {
            Assert.Equal(plan.Parts[i - 1].End, plan.Parts[i].Start, 3); // no holes, in order
            Assert.False(plan.Parts[i - 1].Fast && plan.Parts[i].Fast);
        }

        Assert.Contains(plan.Scenes, s => s.Text.StartsWith("nein", StringComparison.Ordinal)); // the best scene is in
        Assert.All(plan.Parts.Where(p => p.Fast), p => Assert.InRange(p.OutputSeconds, 0.3, 2.51));
    }

    [Fact]
    public void Woerter_landen_an_der_richtigen_Stelle_im_Highlight()
    {
        var scenes = HighlightPlanner.Scenes(Words, [], 1200);
        var plan = HighlightPlanner.Plan(scenes, Words, 1200, 600);
        Assert.Equal(Words.Count, plan.Words.Count);
        var outPos = 0.0;
        foreach (var p in plan.Parts)
        {
            if (!p.Fast)
            {
                var first = Words.First(w => w.Start >= p.Start);
                Assert.Equal(outPos + (first.Start - p.Start), plan.Words.First(w => w.Text == first.Text).Start, 3);
                break;
            }

            outPos += p.OutputSeconds;
        }

        Assert.True(plan.Words.Zip(plan.Words.Skip(1)).All(x => x.First.Start <= x.Second.Start));
        Assert.True(plan.Words[^1].End <= plan.Seconds + 0.01);
    }

    [Fact]
    public void Claude_Auswahl_geht_vor()
    {
        var scenes = HighlightPlanner.Scenes(Words, [], 1200);
        var ja = scenes.FindIndex(s => s.Text == "ja");
        var plan = HighlightPlanner.Plan(scenes, Words, 1200, 4, [ja]);
        Assert.Equal("ja", plan.Scenes[0].Text);
    }

    [Fact]
    public void Zeitraffer_dauert_hoechstens_zweieinhalb_Sekunden()
    {
        Assert.Equal(1800 / 2.5, HighlightPlanner.FastSpeed(1800), 3);
        Assert.Equal(4, HighlightPlanner.FastSpeed(3), 3);
    }

    [Fact]
    public void Zeitraffer_Teil_ist_stumm_und_schnell()
    {
        var info = new VideoInfo(1920, 1080, 1200, true) { AudioTracks = ["Mix", "Mic", "Game"], FrameRate = 60 };
        var args = HighlightRenderer.PartArgs("in.mp4", info, new HighlightPart(100, 400, 150), "p.mkv");
        Assert.Contains("nokey", args);
        Assert.Contains("anullsrc=r=48000:cl=stereo", args);
        Assert.Equal(3, args.Count(a => a == "1:a:0"));
        Assert.Contains(args, a => a.StartsWith("setpts=(PTS-STARTPTS)/150,fps=60", StringComparison.Ordinal));
        var normal = HighlightRenderer.PartArgs("in.mp4", info, new HighlightPart(400, 410, 1), "p.mkv");
        Assert.Contains("0:a:2", normal);
        Assert.DoesNotContain("nokey", normal);
    }

    [Fact]
    public void Claude_Antwort_wird_gelesen()
    {
        Assert.Equal([2, 0], ClaudeSceneRanker.ParsePicks("{\"picks\":[2,0,2,9]}", 3));
    }
}

public class CutRoomPreviewTests
{
    [Fact]
    public void Schnitt_Vorschau_hat_eine_gemischte_Tonspur_und_30_fps()
    {
        var info = new VideoInfo(1080, 1920, 60, true) { AudioTracks = ["Mic", "Game", "Musik"], FrameRate = 60 };
        var args = PlayerPreview.EditArgs(info, "in.mp4", "out.mp4");
        Assert.Contains(args, a => a.Contains("amix=inputs=3", StringComparison.Ordinal));
        Assert.Contains(args, a => a.StartsWith("scale=-2:", StringComparison.Ordinal) && a.Contains("fps=30", StringComparison.Ordinal));
        Assert.Equal(2, args.Count(a => a == "-map")); // picture + the one mixed track
        var clip = new VideoInfo(1080, 1920, 60, true) { AudioTracks = [PlayerPreview.MixTrackName, "Mic"] };
        Assert.Contains(PlayerPreview.EditArgs(clip, "in.mp4", "o.mp4"), a => a.StartsWith("[0:a:0]loudnorm", StringComparison.Ordinal)); // the mix, made loud
    }
}

public class CutRoomTransformTests
{
    [Fact]
    public void Zoom_und_Position_landen_im_Export()
    {
        var p = new UCut.CutRoom.EditProject
        {
            Source = "in.mp4", SourceDuration = 10, Width = 1080, Height = 1920,
            Segments = [new() { In = 0, Out = 4 }, new() { In = 4, Out = 8, Scale = 1.5, X = 0.1, Y = -0.05, Rotation = 10 }],
        };
        var args = UCut.CutRoom.EditRenderer.BuildArguments(p, new UCut.CutRoom.ExportOptions(), "out.mp4");
        var graph = args[args.IndexOf("-filter_complex") + 1];
        Assert.Contains("scale=1620:2880", graph, StringComparison.Ordinal);
        Assert.Contains("overlay=x='(W-w)/2+108':y='(H-h)/2+-96'", graph, StringComparison.Ordinal);
        Assert.Contains("rotate=", graph, StringComparison.Ordinal);
        Assert.Contains("[0:v]trim=start=0:end=4,setpts=PTS-STARTPTS[v0];", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void Teilen_behaelt_den_Zoom()
    {
        var p = new UCut.CutRoom.EditProject { SourceDuration = 10, Segments = [new() { In = 0, Out = 10, Scale = 2, X = 0.2 }] };
        Assert.True(p.SplitAt(5));
        Assert.Equal(2, p.Segments[1].Scale);
        Assert.Equal(0.2, p.Segments[1].X);
    }
}

public class CutRoomKeyframeTests
{
    private static UCut.CutRoom.EditSegment Seg() => new()
    {
        In = 10, Out = 20,
        Keyframes = [new() { Time = 12 }, new() { Time = 14, Scale = 3, Y = 0.6 }],
    };

    [Fact]
    public void Keyframes_werden_weich_ueberblendet()
    {
        var s = Seg();
        Assert.Equal(1, s.TransformAt(11).Scale);
        Assert.Equal(2, s.TransformAt(13).Scale, 3);          // halfway, smoothstep(0.5) = 0.5
        Assert.True(s.TransformAt(12.5).Scale < 1.5);         // slow start
        Assert.Equal(3, s.TransformAt(19).Scale);
        Assert.Equal(0.6, s.TransformAt(19).Y, 3);
    }

    [Fact]
    public void Keyframe_Zoom_kommt_in_den_Export()
    {
        var p = new UCut.CutRoom.EditProject { Source = "in.mp4", SourceDuration = 30, Width = 1080, Height = 1920, FrameRate = 60, Segments = [Seg()] };
        var args = UCut.CutRoom.EditRenderer.BuildArguments(p, new UCut.CutRoom.ExportOptions(), "out.mp4");
        var graph = args[args.IndexOf("-filter_complex") + 1];
        Assert.Contains("fps=60,perspective=", graph, StringComparison.Ordinal);
        Assert.Contains("eval=frame", graph, StringComparison.Ordinal);
        Assert.Contains("(in/60+10)", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void Teilen_behaelt_Keyframes_an_ihrer_Stelle()
    {
        var p = new UCut.CutRoom.EditProject { SourceDuration = 30, Segments = [Seg()] };
        p.Segments[0].In = 0;
        Assert.True(p.SplitAt(13));
        Assert.Equal(2, p.Segments[1].Keyframes.Count);
        Assert.Equal(p.Segments[0].TransformAt(13).Scale, p.Segments[1].TransformAt(13).Scale, 6);
    }
}

public class KeepOriginalTests
{
    [Fact]
    public void Unveraendert_kopiert_nur_ohne_neu_zu_kodieren()
    {
        var args = UCut.Pipeline.ClipPipeline.KeepOriginalCommand("in.mkv", "out.mp4");
        Assert.Contains("copy", args);
        Assert.DoesNotContain("libx264", args);
        Assert.Contains("0:a?", args);
    }
}
