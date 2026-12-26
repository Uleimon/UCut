using UCut.Media;
using UCut.Reels;
using UCut.Transcription;

namespace UCut.Tests;

public class StoryReelTests
{
    private static List<ReelWord> Say(double start, Speaker who, params string[] words) =>
        words.Select((w, i) => new ReelWord(w, start + (i * 0.3), start + (i * 0.3) + 0.25, who)).ToList();

    private const string PlanJson = """
        {"skip_reason":"","reels":[{"title":"Uli fällt in die Grube","story":"ULEI springt und fällt.","hook":[{"text":"er dachte","color":"white"},{"text":"sicher","color":"green"}],
          "emoji":"😭","ranges":[{"start":2,"end":6},{"start":8,"end":11}],"big":[{"start":9,"end":9.2,"shake":true}],"slow_zoom":[{"start":3,"end":5}],
          "pointe":[{"time":9.5,"text":"WEG"}],"sfx":[{"kind":"boom","time":9.5},{"kind":"laser","time":1}],"replace_gameplay":{"use":false,"before":0,"broll_start":0},
          "caption_skip":[{"start":10,"end":10.5}],"caption_fix":[{"from":"grupe","to":"Grube"}],"hashtags":["#fail","gaming"],"unused":["0:40 Schrei"]}]}
        """;

    [Fact]
    public void Claudes_Plan_wird_gelesen_und_Unsinn_fliegt_raus()
    {
        var answer = StoryPlanJson.Parse(PlanJson, 12);
        var plan = Assert.Single(answer.Reels);
        Assert.Null(answer.SkipReason);
        Assert.Equal("sicher", Assert.Single(plan.Hook, h => h.Green).Text);
        Assert.Equal(2, plan.Ranges.Count);
        Assert.Single(plan.Sfx); // "laser" is not one of Ulei's effects
        Assert.Null(plan.ReplaceGameplay); // use = false
        Assert.Equal(["fail", "gaming"], plan.Hashtags);
        Assert.Equal("Grube", plan.CaptionFix["grupe"]);

        var none = StoryPlanJson.Parse("""{"reels":[],"skip_reason":"Nur Menü, keine Story."}""", 30);
        Assert.Empty(none.Reels);
        Assert.Equal("Nur Menü, keine Story.", none.SkipReason);
    }

    [Fact]
    public void Pausen_ueber_015_Sekunden_fliegen_raus_ohne_ein_Wort_zu_schneiden()
    {
        var words = new List<ReelWord> { new("hallo", 1.0, 1.4, Speaker.Ich), new("du", 1.5, 1.7, Speaker.Ich), new("da", 3.0, 3.3, Speaker.Vc) };
        var pieces = PauseCutter.Cut([new TimeSpanRange(0, 5)], words, [], 0.02);
        Assert.Equal(2, pieces.Count); // 1.75 -> 2.95 is quiet: cut
        Assert.Equal(0.95, pieces[0].In, 3);
        Assert.Equal(1.75, pieces[0].Out, 3);
        Assert.Equal(pieces[0].ReelEnd, pieces[1].ReelStart, 6);
        Assert.Equal(2.95, pieces[1].In, 3);

        // loud voice without words (laughing) is kept
        var levels = Enumerable.Repeat(-60.0, 250).ToList();
        for (var i = 100; i < 150; i++)
        {
            levels[i] = -20;
        }

        var withLaugh = PauseCutter.Cut([new TimeSpanRange(0, 5)], words, levels, 0.02);
        Assert.Contains(withLaugh, p => p.In <= 2.0 && p.Out >= 2.95);
        Assert.Equal(1.0 + 0.4 - 0.05, PauseCutter.ToReel(pieces, 1.4)!.Value + 0.95 - 0.05, 3);
        Assert.Null(PauseCutter.ToReel(pieces, 2.3));
        Assert.Equal(pieces[1].ReelStart, PauseCutter.ToReelNearest(pieces, 2.3));
    }

    [Fact]
    public void Wenige_Schnitte_nur_lange_Stille_fliegt_raus_und_keine_Sounds()
    {
        var words = new List<ReelWord> { new("a", 1.0, 1.4, Speaker.Ich), new("b", 2.6, 3.0, Speaker.Ich), new("c", 6.0, 6.4, Speaker.Ich) };
        var pieces = PauseCutter.Cut([new TimeSpanRange(0, 8)], words, [], 0.02, 1.5);
        Assert.Equal(2, pieces.Count); // 1.2 s pause stays, 3 s pause is cut
        Assert.Equal(0.7, pieces[0].In, 3); // a quarter second of breath
        Assert.Equal(3.3, pieces[0].Out, 3);

        var edit = new ReelEdit(pieces, [(1, 2, false)], [], [("boom", 2)], null) { Sounds = false };
        Assert.Empty(ReelRenderer.AllSfx(edit));
        var args = string.Join(' ', ReelRenderer.EffectsArgs("in.mkv", edit, "reel.ass", 1080, 1920, 60, "out.mkv"));
        Assert.DoesNotContain("aevalsrc", args, StringComparison.Ordinal);
        Assert.DoesNotContain("anoisesrc", args, StringComparison.Ordinal);
    }

    [Fact]
    public void Bereichsgrenzen_rutschen_an_Wortgrenzen()
    {
        var words = Say(1, Speaker.Ich, "a", "b", "c");
        var r = StoryReelBuilder.SnapToWords([new TimeSpanRange(1.1, 1.4), new TimeSpanRange(1.5, 3)], words);
        var one = Assert.Single(r);
        Assert.Equal(1.0, one.Start, 3);
        Assert.Equal(3.0, one.End, 3);
    }

    [Fact]
    public void Name_ist_immer_ULEI_und_Verhoerer_werden_korrigiert()
    {
        var fixes = new Dictionary<string, string> { ["grupe"] = "Grube" };
        Assert.Equal("ULEI!", ReelAss.Fix("Uli!", fixes));
        Assert.Equal("ULEI,", ReelAss.Fix("Ulay,", fixes));
        Assert.Equal("Grube", ReelAss.Fix("Grupe", fixes));
        Assert.Equal("Ulrich", ReelAss.Fix("Ulrich", fixes));
    }

    [Fact]
    public void Untertitel_haben_2_bis_4_Woerter_und_der_Voice_Chat_einen_Kopfhoerer()
    {
        List<ReelWord> words = [.. Say(0, Speaker.Ich, "eins", "zwei", "drei", "vier", "fünf", "sechs"), .. Say(1.8, Speaker.Vc, "was", "machst", "du")];
        var caps = ReelAss.Captions(words, 10);
        Assert.All(caps, c => Assert.InRange(c.Text.Split(' ').Length, 1, 4));
        Assert.Equal(Speaker.Vc, caps[^1].Speaker);
        var plan = StoryPlanJson.Parse(PlanJson, 12).Reels[0];
        var ass = ReelAss.Build(plan, caps, [(5.0, "WEG")], 8, 3);
        Assert.Contains("🎧", ass, StringComparison.Ordinal);
        Assert.Contains("Style: Cap,Impact", ass, StringComparison.Ordinal);
        Assert.Contains("Style: Hook,Arial,78,", ass, StringComparison.Ordinal); // like the reference shorts
        Assert.Contains("Er dachte sicher", ass, StringComparison.Ordinal); // normal case, all white
        Assert.Contains(",Emoji,,", ass, StringComparison.Ordinal); // 😭 drawn in colour
        Assert.Contains("ULEIMON", ass, StringComparison.Ordinal);
        Assert.Contains("Twitch: Uleimon\\NYouTube: Uleimon", ass, StringComparison.Ordinal);
        Assert.Contains("Dialogue: 4,0:00:08.00,0:00:11.00,Card", ass, StringComparison.Ordinal);
    }

    [Fact]
    public void Hook_Emojis_werden_farbig_gezeichnet()
    {
        foreach (var e in new[] { "😭", "🫣", "🤡", "🔥", "💀" })
        {
            Assert.True(ReelEmoji.CanDraw(e), e);
        }

        var plan = StoryPlanJson.Parse(PlanJson, 12).Reels[0];
        var ass = ReelAss.Build(plan, [], [], 8, 3);
        Assert.Contains(",Emoji,,", ass, StringComparison.Ordinal);
        Assert.DoesNotContain("😭", ass, StringComparison.Ordinal); // drawn, not as font glyph
        Assert.Contains("\\h\\h", ass, StringComparison.Ordinal);

        if (Environment.GetEnvironmentVariable("UCUT_EMOJI_OUT") is { } dir)
        {
            foreach (var e in new[] { "😭", "🫣", "🤡", "🔥", "💀" })
            {
                plan.Emoji = e;
                File.WriteAllText(Path.Combine(dir, $"e{char.ConvertToUtf32(e, 0):X}.ass"), ReelAss.Build(plan, [], [], 8, 3));
            }
        }
    }

    [Fact]
    public void Effekte_kommen_in_Reel_Zeit_und_Punch_ins_dauern_mindestens_eine_halbe_Sekunde()
    {
        var plan = StoryPlanJson.Parse(PlanJson, 12).Reels[0];
        var pieces = new List<ReelPiece> { new(2, 6, 0), new(8, 11, 4) };
        var edit = StoryReelBuilder.MapEdit(pieces, plan);
        var punch = Assert.Single(edit.Punch);
        Assert.Equal(5.0, punch.Start, 3);
        Assert.Equal(5.5, punch.End, 3);
        Assert.True(punch.Shake);
        Assert.Equal((1.0, 3.0), Assert.Single(edit.SlowZoom));
        Assert.Equal(("boom", 5.5), Assert.Single(edit.Sfx));
        var sfx = ReelRenderer.AllSfx(edit);
        Assert.Equal(("pop", 0.0), sfx[0]);
        Assert.Contains(sfx, s => s.Kind == "whoosh" && s.Start < 5);
        Assert.Equal(("accent", 7.0), sfx[^1]);
    }

    [Fact]
    public void Dateinamen_werden_nie_ueberschrieben()
    {
        var dir = Directory.CreateTempSubdirectory("reelname-").FullName;
        try
        {
            Assert.Equal("ULEI_Uli_fällt_in_die_Grube_Reel.mp4", Path.GetFileName(StoryReelBuilder.FreeName(dir, "Uli fällt in die Grube!", 1, 1)));
            File.WriteAllText(Path.Combine(dir, "ULEI_Story_Teil2_Reel.mp4"), "");
            Assert.Equal("ULEI_Story_Teil2_Reel_2.mp4", Path.GetFileName(StoryReelBuilder.FreeName(dir, "???", 2, 2)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Rohvideos_aeltestes_zuerst_frische_warten_Sperre_und_Liste()
    {
        var dir = Directory.CreateTempSubdirectory("roh-").FullName;
        try
        {
            var raw = Path.Combine(dir, "Rohvideo");
            Directory.CreateDirectory(raw);
            var now = DateTime.Now;
            foreach (var (name, age) in new[] { ("b.mp4", 20), ("a.mp4", 60), ("neu.mp4", 2), ("fertig.mp4", 90), ("notiz.txt", 90) })
            {
                var p = Path.Combine(raw, name);
                File.WriteAllText(p, "");
                File.SetLastWriteTime(p, now.AddMinutes(-age));
            }

            var tools = RawVideos.ToolFolder(dir);
            Directory.CreateDirectory(tools);
            File.WriteAllText(Path.Combine(tools, "verarbeitet.json"), """[{"datei":"fertig.mp4","status":"fertig","datum":"2026-12-01"}]""");
            var done = RawVideos.Load(tools);
            Assert.Equal("fertig", done["fertig.mp4"].Status);
            Assert.Equal(["a.mp4", "b.mp4"], RawVideos.Pending(raw, done, now).Select(Path.GetFileName));

            // a failed video is tried again, at most three times
            done["b.mp4"] = RawVideos.ToEntry(new RawResult("fehler", [], "kaputt", null), now);
            Assert.Contains(Path.Combine(raw, "b.mp4"), RawVideos.Pending(raw, done, now));
            done["b.mp4"] = RawVideos.ToEntry(new RawResult("fehler", [], "kaputt", null), now, RawVideos.ToEntry(new RawResult("fehler", [], "kaputt", null), now, done["b.mp4"]));
            Assert.Equal(3, done["b.mp4"].Attempts);
            Assert.DoesNotContain(Path.Combine(raw, "b.mp4"), RawVideos.Pending(raw, done, now));
            done.Remove("b.mp4");

            done["a.mp4"] = new ProcessedEntry("übersprungen", "2026-12-18", null, "x_HINWEIS.md", null, "kein Format");
            RawVideos.Save(tools, done);
            var again = RawVideos.Load(tools);
            Assert.Equal("kein Format", again["a.mp4"].Reason);
            RawVideos.Save(tools, new Dictionary<string, ProcessedEntry> { ["x.mp4"] = new("fehler", "d", null, null, null, "y") { Attempts = 2 } });
            Assert.Equal(2, RawVideos.Load(tools)["x.mp4"].Attempts);
            RawVideos.Save(tools, again);
            Assert.Contains("\"übersprungen\"", File.ReadAllText(Path.Combine(tools, "verarbeitet.json")), StringComparison.Ordinal);

            Assert.True(RawVideos.TryLock(tools, now));
            Assert.False(RawVideos.TryLock(tools, now));
            File.SetLastWriteTime(Path.Combine(tools, "auto.lock"), now.AddHours(-4));
            Assert.True(RawVideos.TryLock(tools, now)); // stale lock removed
            RawVideos.Unlock(tools);
            Assert.False(File.Exists(Path.Combine(tools, "auto.lock")));

            // a lock UClip left behind (its process is gone) does not block; a foreign one does
            File.WriteAllText(Path.Combine(tools, "auto.lock"), "UClip Story-Reel 2026-12-19 01:00:00 (Prozess 999999)");
            Assert.True(RawVideos.TryLock(tools, now));
            RawVideos.Unlock(tools);
            File.WriteAllText(Path.Combine(tools, "auto.lock"), "Auto-Schnitt läuft");
            Assert.False(RawVideos.TryLock(tools, now));
            Assert.Contains("Auto-Schnitt läuft", RawVideos.LockText(tools, now), StringComparison.Ordinal);
            RawVideos.Unlock(tools);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Falsches_Format_wird_nicht_geraten()
    {
        Assert.Null(StoryReelBuilder.FormatProblem(new VideoInfo(1080, 1920, 60, true) { AudioTracks = ["a", "b", "c"] }));
        Assert.Contains("1920x1080", StoryReelBuilder.FormatProblem(new VideoInfo(1920, 1080, 60, true) { AudioTracks = ["a", "b", "c"] }), StringComparison.Ordinal);
        Assert.Contains("Tonspur", StoryReelBuilder.FormatProblem(new VideoInfo(1080, 1920, 60, true) { AudioTracks = ["a"] }), StringComparison.Ordinal);
    }

    [Fact]
    public void Claude_Code_Antwort_wird_gelesen_auch_mit_Text_drumherum()
    {
        var stdout = "{\"type\":\"result\",\"is_error\":false,\"result\":\"Hier ist der Plan:\\n```json\\n{\\\"reels\\\":[],\\\"skip_reason\\\":\\\"nix\\\"}\\n```\"}";
        var json = ClaudeCodeStoryWriter.ExtractJson(ClaudeCodeStoryWriter.ResultText(stdout));
        Assert.Equal("nix", StoryPlanJson.Parse(json, 10).SkipReason);
        Assert.Throws<InvalidOperationException>(() => ClaudeCodeStoryWriter.ResultText("{\"is_error\":true,\"result\":\"Limit erreicht\"}"));
        Assert.Throws<InvalidDataException>(() => ClaudeCodeStoryWriter.ExtractJson("kein plan"));
    }

    [Fact]
    public void Claude_Code_Texte_fuer_normale_Clips_werden_gelesen()
    {
        var text = "Klar:\n{\"funniness\":7,\"funniness_reason\":\"gut\",\"title\":\"Er sah mich nicht 💀\",\"screen_hook\":\"Er sah mich nicht\",\"mood\":\"lustig\",\"tiktok_caption\":\"t #a\",\"youtube_title\":\"y #shorts\",\"youtube_description\":\"d\",\"hashtags\":[\"#a\"]}";
        var clip = UCut.Analysis.ClaudeClipWriter.Parse(UCut.Analysis.ClaudeCode.ExtractJson(text));
        Assert.Equal(7, clip.Funniness);
        Assert.Equal("lustig", clip.Mood);
        Assert.Contains("Transkript", UCut.Analysis.ClaudeClipWriter.UserPrompt(new UCut.Analysis.ClipContext("hallo", "GTA", 20, [], [], "Uleimon")), StringComparison.Ordinal);
    }

    /// <summary>Only with UCUT_CC_TEST: runs the real claude command (here it is not signed in, so it must fail cleanly).</summary>
    [Fact]
    public async Task Claude_Code_wird_wirklich_aufgerufen()
    {
        if (Environment.GetEnvironmentVariable("UCUT_CC_TEST") is null || ClaudeCodeStoryWriter.Find() is not { } exe)
        {
            return;
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ClaudeCodeStoryWriter(exe).PlanAsync("roh.mp4", 30, Say(1, Speaker.Ich, "hallo"), []));
        Assert.StartsWith("Claude Code", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ohne_KI_wird_die_lauteste_Stelle_die_Pointe()
    {
        const double step = 0.02;
        var levels = Enumerable.Repeat(-50.0, (int)(60 / step)).ToList();
        for (var i = (int)(40 / step); i < (int)(41.5 / step); i++)
        {
            levels[i] = -10; // loud laugh at 40 s
        }

        for (var i = (int)(30 / step); i < (int)(31 / step); i++)
        {
            levels[i] = -22;
        }

        List<ReelWord> words = [.. Say(15, Speaker.Ich, "okay", "wir", "gehen", "rein"), .. Say(25, Speaker.Vc, "pass", "auf"), .. Say(39.9, Speaker.Ich, "NEIN!")];
        var answer = SimpleStoryPlanner.Plan("roh.mp4", 60, words, levels, step);
        var plan = Assert.Single(answer.Reels);
        var range = Assert.Single(plan.Ranges);
        Assert.InRange(range.Start, 14, 15);
        Assert.InRange(range.End, 43, 44);
        Assert.Equal("NEIN", Assert.Single(plan.Pointe).Text);
        Assert.Contains(plan.Big, b => b.Start <= 40 && b.End >= 40 && b.Shake);
        Assert.Contains(plan.Big, b => b.Start <= 30.5 && b.End >= 30.5);
        Assert.Single(plan.Hook, h => h.Green);

        var silent = SimpleStoryPlanner.Plan("roh.mp4", 60, words, Enumerable.Repeat(-50.0, 3000).ToList(), step);
        Assert.Empty(silent.Reels);
        Assert.NotNull(silent.SkipReason);
    }

    private sealed class FakeTranscriber(Func<string, Transcript> f) : ITranscriber
    {
        public Task<Transcript> TranscribeAsync(string wav16kMono, CancellationToken ct = default) => Task.FromResult(f(wav16kMono));
    }

    private static bool HasFfmpeg()
    {
        try
        {
            return ProcessRunner.RunAsync("ffmpeg", ["-version"]).Result.ExitCode == 0;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    /// <summary>Real render. UCUT_REEL_VIDEO = a Backtrack video to use instead of a made-up one; UCUT_REEL_OUT keeps the result.</summary>
    [Fact]
    public async Task Ein_Story_Reel_wird_wirklich_gebaut_und_geprueft()
    {
        if (!HasFfmpeg())
        {
            return;
        }

        var keep = Environment.GetEnvironmentVariable("UCUT_REEL_OUT");
        var dir = keep ?? Directory.CreateTempSubdirectory("reel-").FullName;
        try
        {
            var video = Environment.GetEnvironmentVariable("UCUT_REEL_VIDEO");
            var json = PlanJson;
            if (video is null)
            {
                video = Path.Combine(dir, "roh.mp4");
                await ProcessRunner.RunCheckedAsync("ffmpeg", ["-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1080x1920:rate=60:duration=12",
                    "-f", "lavfi", "-i", "sine=f=300:d=12", "-f", "lavfi", "-i", "sine=f=500:d=12", "-f", "lavfi", "-i", "sine=f=90:d=12",
                    "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:a", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", video]);
            }
            else
            {
                json = json.Replace("\"ranges\":[{\"start\":2,\"end\":6},{\"start\":8,\"end\":11}]", "\"ranges\":[{\"start\":20,\"end\":34},{\"start\":60,\"end\":72}]", StringComparison.Ordinal)
                           .Replace("{\"start\":9,\"end\":9.2,\"shake\":true}", "{\"start\":22,\"end\":24,\"shake\":false},{\"start\":66,\"end\":68,\"shake\":true}", StringComparison.Ordinal)
                           .Replace("\"slow_zoom\":[{\"start\":3,\"end\":5}]", "\"slow_zoom\":[{\"start\":62,\"end\":65}]", StringComparison.Ordinal)
                           .Replace("\"time\":9.5", "\"time\":69", StringComparison.Ordinal)
                           .Replace("{\"use\":false,\"before\":0,\"broll_start\":0}", "{\"use\":true,\"before\":26,\"broll_start\":100}", StringComparison.Ordinal);
            }

            var ffmpeg = new Ffmpeg("ffmpeg", "ffprobe");
            var builder = new StoryReelBuilder(ffmpeg, new FakeTranscriber(wav => wav.Contains("spur0", StringComparison.Ordinal)
                    ? new Transcript([.. Say(2.2, Speaker.Ich, "uli", "spring", "jetzt", "da", "rüber").Concat(Say(21, Speaker.Ich, "ich", "spring", "jetzt", "da", "rüber", "Uli"))
                                       .Concat(Say(68.5, Speaker.Ich, "weg", "einfach", "weg")).Select(w => new Word(w.Text, w.Start, w.End))])
                    : new Transcript([.. Say(8.2, Speaker.Vc, "was", "machst", "du").Concat(Say(62, Speaker.Vc, "was", "machst", "du", "da")).Select(w => new Word(w.Text, w.Start, w.End))])),
                _ => { }, Path.Combine(dir, "Clips"))
            {
                Planner = (_, duration, words, sheets, _) =>
                {
                    Assert.Contains(sheets, s => s.What.StartsWith("Facecam", StringComparison.Ordinal) && File.Exists(s.File));
                    Assert.Contains(words, w => w.Speaker == Speaker.Vc);
                    return Task.FromResult(StoryPlanJson.Parse(json, duration));
                },
            };

            var result = await builder.BuildAsync(video);
            Assert.Equal("fertig", result.Status);
            var reel = Assert.Single(result.Reels);
            Assert.True(File.Exists(reel.Video));
            Assert.StartsWith("ULEI_", Path.GetFileName(reel.Video), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.ChangeExtension(reel.Video, ".json")));
            Assert.True(File.Exists(reel.Storyboard));
            Assert.True(File.Exists(Path.ChangeExtension(reel.Storyboard, ".jpg")));
            Assert.Equal(1080, reel.Check.Width);
            Assert.Equal(1920, reel.Check.Height);
            Assert.InRange(reel.Check.Fps, 59.5, 60.5);
            Assert.InRange(reel.Check.Lufs, -14.6, -13.4);
            Assert.True(reel.Check.TruePeak <= -0.9, $"True Peak {reel.Check.TruePeak}");
            Assert.True(File.Exists(video)); // the raw video stays
        }
        finally
        {
            if (keep is null)
            {
                Directory.Delete(dir, true);
            }
        }
    }
}

public class LoneSurrogateTests
{
    [Fact]
    public void Halbe_Emojis_werden_entfernt_und_nicht_zerschnitten()
    {
        var half = "Hallo " + "😭"[0] + " du 😭";
        Assert.Equal("Hallo  du 😭", UCut.Captions.TextFit.Clean(half));
        Assert.Equal("ab", UCut.Captions.TextFit.Cut("ab😭", 3)); // not half of the emoji
        var path = Path.GetTempFileName();
        File.WriteAllText(path, UCut.Captions.TextFit.Clean(half)); // threw before
        File.Delete(path);
    }
}
