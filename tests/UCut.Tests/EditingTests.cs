using UCut.Editing;
using UCut.Settings;
using UCut.Transcription;

namespace UCut.Tests;

public class EditingTests
{
    [Fact]
    public void Toter_Anfang_wird_weggeschnitten()
    {
        var plan = CutPlanner.Plan(12, new Transcript([new Word("Ich", 2.8, 3.0)]), new CutSettings());
        Assert.Equal(2.4, plan.Start, 3);
        Assert.Equal(12, plan.End, 3);
        Assert.NotNull(plan.Reason);
    }

    [Fact]
    public void Kurzer_Anfang_bleibt()
    {
        var plan = CutPlanner.Plan(12, new Transcript([new Word("Ich", 0.5, 0.8)]), new CutSettings());
        Assert.Equal(0, plan.Start);
        Assert.Null(plan.Reason);
    }

    [Fact]
    public void Ohne_Sprache_wird_nur_die_Laenge_begrenzt()
    {
        var plan = CutPlanner.Plan(90, new Transcript([]), new CutSettings { MaxLengthSeconds = 60, KeepEndOfLongClips = false });
        Assert.Equal(0, plan.Start);
        Assert.Equal(60, plan.End);
    }

    [Fact]
    public void Langer_Backtrack_behaelt_das_Ende()
    {
        // 150 s Backtrack: der Moment ist am Schluss, nicht in der ersten Minute
        var plan = CutPlanner.Plan(150, new Transcript([]), new CutSettings { MaxLengthSeconds = 60 });
        Assert.Equal(90, plan.Start);
        Assert.Equal(150, plan.End);
        Assert.Contains("letzten", plan.Reason);
    }

    [Fact]
    public void Langer_Clip_beginnt_am_Satzanfang_statt_mitten_im_Wort()
    {
        var words = new Transcript([
            new Word("und", 89.6, 90.2),   // läuft über die 90-s-Grenze
            new Word("dann", 90.25, 90.6), // kein Satzanfang (keine Pause)
            new Word("Ja,", 92.0, 92.3),   // Pause davor: neuer Satz
            new Word("da", 92.35, 92.5),
        ]);
        var plan = CutPlanner.Plan(150, words, new CutSettings { MaxLengthSeconds = 60, LeadInSeconds = 0.25 });
        Assert.Equal(91.75, plan.Start, 3);
        Assert.Equal(150, plan.End);
    }

    [Fact]
    public void Kurzer_Clip_bleibt_wie_bisher()
    {
        var plan = CutPlanner.Plan(45, new Transcript([new Word("Ich", 0.5, 0.8)]), new CutSettings { MaxLengthSeconds = 60 });
        Assert.Equal(0, plan.Start);
        Assert.Equal(45, plan.End);
    }

    [Fact]
    public void Renderbefehl_deckt_ab_legt_Logo_drueber_und_brennt_Untertitel_ein()
    {
        var logo = new LogoSettings();
        var job = new RenderJob("in.mp4", "out.mp4", new CutPlan(2.4, 12, null), 910, 1620, "captions.ass", "logo.png", logo, null);
        var args = RenderCommand.Build(job);
        var graph = args[args.IndexOf("-filter_complex") + 1];

        Assert.Equal("2.4", args[args.IndexOf("-ss") + 1]);
        Assert.Equal("9.6", args[args.IndexOf("-t") + 1]);
        Assert.Contains("drawbox=x=330:y=478:w=232:h=52:color=0x2B2122:t=fill", graph, StringComparison.Ordinal);
        Assert.Contains("[1:v]scale=300:-1[logo]", graph, StringComparison.Ordinal);
        Assert.Contains("overlay=x=446-w/2:y=505-h/2", graph, StringComparison.Ordinal);
        Assert.Contains("ass=captions.ass[v3]", graph, StringComparison.Ordinal);
        Assert.Equal("[v3]", args[args.IndexOf("-map") + 1]);
    }

    [Fact]
    public void Ohne_Logo_und_Untertitel_nur_Lautstaerke_Ausgleich()
    {
        var job = new RenderJob("in.mp4", "out.mp4", new CutPlan(0, 5, null), 1080, 1920, null, null, new LogoSettings(), null);
        var args = RenderCommand.Build(job);
        var graph = args[args.IndexOf("-filter_complex") + 1];
        Assert.Equal("[0:a:0]anull[mixraw];[mixraw]" + AudioPlan.Loudness + "[aout]", graph); // quiet OBS sound brought to -14 LUFS
        Assert.Equal("0:v", args[args.IndexOf("-map") + 1]);
    }

    [Fact]
    public void Mehrere_Tonspuren_werden_zu_einer_gemischt()
    {
        var job = new RenderJob("in.mp4", "out.mp4", new CutPlan(0, 5, null), 1080, 1920, null, null, new LogoSettings(), null, AudioTracks: 3);
        var args = RenderCommand.Build(job);
        var graph = args[args.IndexOf("-filter_complex") + 1];
        Assert.Contains("[0:a:0][0:a:1][0:a:2]amix=inputs=3", graph, StringComparison.Ordinal);
        Assert.Contains("[aout]", args);
        Assert.Contains("0:v", args);
        Assert.DoesNotContain("0:a?", args);
    }

    [Fact]
    public async Task Clip_mit_stummer_erster_Tonspur_hat_trotzdem_Ton()
    {
        // wie Aitum Backtrack: Spur 1 fast still, Spur 2 hat den Ton, Spur 3 leer
        var dir = Directory.CreateTempSubdirectory("ucut-mix-");
        try
        {
            var src = Path.Combine(dir.FullName, "in.mp4");
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", [
                "-v", "error", "-y", "-f", "lavfi", "-i", "color=c=gray:s=180x320:d=2", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:a", "-t", "2", "-c:v", "libx264", "-c:a", "aac", src]);
            var ff = new UCut.Media.Ffmpeg("ffmpeg", "ffprobe");
            var info = await ff.ProbeAsync(src);
            Assert.Equal(3, info.AudioTracks.Count);

            var outFile = Path.Combine(dir.FullName, "out.mp4");
            var job = new RenderJob(src, outFile, new CutPlan(0, 2, null), 180, 320, null, null, new LogoSettings(), null, AudioTracks: info.AudioTracks.Count);
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", RenderCommand.Build(job), dir.FullName);

            var outInfo = await ff.ProbeAsync(outFile);
            Assert.Single(outInfo.AudioTracks);
            var pcm = await ff.ReadPcmAsync(outFile, 0.2, 1.5, 8000);
            // sine at 1/8 full scale is about 4096; mono to stereo and back can take 3 dB off, so 1000 means "clearly not silent"
            var peak = pcm.Max(v => Math.Abs((int)v));
            Assert.True(peak > 1000, $"Ausgabe ist stumm (Spitze {peak})");

            var mixed = await ff.ReadPcmAsync(src, 0.2, 1.5, 8000, info.AudioTracks.Count);
            var mixedPeak = mixed.Max(v => Math.Abs((int)v));
            Assert.True(mixedPeak > 1000, $"Mischung für Whisper ist stumm (Spitze {mixedPeak})");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Musik_und_einzelne_Tonspuren_fuer_Premiere()
    {
        var dir = Directory.CreateTempSubdirectory("ucut-music-");
        try
        {
            var src = Path.Combine(dir.FullName, "in.mp4");
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", [
                "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=180x320:d=4", "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
                "-f", "lavfi", "-i", "sine=frequency=660:duration=4", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:a", "-t", "4", "-c:v", "libx264", "-c:a", "aac",
                "-metadata:s:a:0", "handler_name=Spiel", "-metadata:s:a:1", "handler_name=Mikro", "-metadata:s:a:2", "handler_name=Discord", src]);
            var musicDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "Musik", "GTA V"));
            var song = Path.Combine(musicDir.FullName, "song.mp3");
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", ["-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=220:duration=1.5", song]);
            Assert.Equal(song, BackgroundMusic.Pick(Path.Combine(dir.FullName, "Musik"), "GTA V", 7));
            Assert.Null(BackgroundMusic.Pick(Path.Combine(dir.FullName, "Musik"), "Minecraft", 7));

            var ff = new UCut.Media.Ffmpeg("ffmpeg", "ffprobe");
            var info = await ff.ProbeAsync(src);
            var outFile = Path.Combine(dir.FullName, "out.mp4");
            var job = new RenderJob(src, outFile, new CutPlan(0.5, 3.5, null), 180, 320, null, null, new LogoSettings(), null,
                AudioTracks: info.AudioTracks.Count, Audio: new AudioPlan(song, 18, true, true, info.AudioTracks));
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", RenderCommand.Build(job), dir.FullName);

            var outInfo = await ff.ProbeAsync(outFile);
            Assert.Equal(["Mix (alles)", "Spiel", "Mikro", "Discord", "Musik"], outInfo.AudioTracks);
            Assert.InRange(outInfo.DurationSeconds, 2.8, 3.3);
            var pcm = await ff.ReadPcmAsync(outFile, 0.2, 2, 8000);
            Assert.True(pcm.Max(v => Math.Abs((int)v)) > 1000, "Mix ist stumm");

            // without separate tracks: only the mix
            var single = Path.Combine(dir.FullName, "single.mp4");
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", RenderCommand.Build(job with { Output = single, Audio = job.Audio! with { SeparateTracks = false } }), dir.FullName);
            Assert.Single((await ff.ProbeAsync(single)).AudioTracks);

            var frames = await ff.ExtractFramesAsync(src, 0.5, 3, 4, dir.FullName);
            Assert.Equal(4, frames.Count);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Titel_und_Hashtags_stehen_im_Video()
    {
        var dir = Directory.CreateTempSubdirectory("ucut-tags-");
        try
        {
            var src = Path.Combine(dir.FullName, "clip.mp4");
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", [
                "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=180x320:d=1", "-f", "lavfi", "-i", "sine=duration=1", "-f", "lavfi", "-i", "sine=duration=1",
                "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-c:a", "aac", "-metadata:s:a:0", "handler_name=Mix (alles)", "-metadata:s:a:1", "handler_name=Mikro", src]);
            var meta = new UCut.Metadata.ClipMetadata { Game = "GTA V" };
            meta.YouTube.Title = "Wer parkt bitte SO? 😭 #shorts";
            meta.YouTube.Description = "Einparken auf GTA-Art.";
            meta.YouTube.Tags = ["gta5", "#fail"];
            meta.TikTok.Caption = "Wer parkt bitte SO? 😭 #gta5 #fail";

            await UCut.Metadata.VideoTags.WriteAsync("ffmpeg", src, meta);

            var r = await UCut.Media.ProcessRunner.RunCheckedAsync("ffprobe", ["-v", "error", "-show_entries", "format_tags", "-of", "json", src]);
            Assert.Contains("Wer parkt bitte SO?", r.StdOut, StringComparison.Ordinal);
            Assert.Contains("#gta5 #fail", r.StdOut, StringComparison.Ordinal);
            Assert.Contains("Einparken auf GTA-Art.", r.StdOut, StringComparison.Ordinal);
            var info = await new UCut.Media.Ffmpeg("ffmpeg", "ffprobe").ProbeAsync(src);
            Assert.Equal(["Mix (alles)", "Mikro"], info.AudioTracks);
            Assert.Single(Directory.GetFiles(dir.FullName));
            Assert.True(meta.TagsInVideo);

            // older clips (made before tags existed) get them in one go
            var game = Directory.CreateDirectory(Path.Combine(dir.FullName, "out", "GTA V"));
            var old = Path.Combine(game.FullName, "alt.mp4");
            File.Copy(src, old);
            var oldMeta = new UCut.Metadata.ClipMetadata { Game = "GTA V", Video = old };
            oldMeta.YouTube.Title = "Alter Clip mit Hook";
            oldMeta.Save(Path.ChangeExtension(old, ".json"));
            Assert.Equal(1, await UCut.Metadata.VideoTags.TagOldClipsAsync("ffmpeg", Path.Combine(dir.FullName, "out")));
            Assert.Contains("Alter Clip mit Hook", (await UCut.Media.ProcessRunner.RunCheckedAsync("ffprobe", ["-v", "error", "-show_entries", "format_tags", "-of", "json", old])).StdOut, StringComparison.Ordinal);
            Assert.Equal(0, await UCut.Metadata.VideoTags.TagOldClipsAsync("ffmpeg", Path.Combine(dir.FullName, "out")));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Volle_Kraft_nur_wenn_niemand_am_PC_ist()
    {
        try
        {
            UCut.Media.Gentle.AwayOverride = () => true;
            UCut.Media.Gentle.FullPowerWhenIdle = true;
            Assert.False(UCut.Media.Gentle.HoldBack);
            Assert.Equal(Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture), UCut.Media.Gentle.EncoderThreads);

            UCut.Media.Gentle.FullPowerWhenIdle = false;
            Assert.True(UCut.Media.Gentle.HoldBack);

            UCut.Media.Gentle.FullPowerWhenIdle = true;
            UCut.Media.Gentle.AwayOverride = () => false;
            Assert.True(UCut.Media.Gentle.HoldBack);
            Assert.Equal(Math.Max(2, Environment.ProcessorCount / 2).ToString(System.Globalization.CultureInfo.InvariantCulture), UCut.Media.Gentle.EncoderThreads);
        }
        finally
        {
            UCut.Media.Gentle.AwayOverride = null;
            UCut.Media.Gentle.FullPowerWhenIdle = true;
        }
    }

    [Fact]
    public async Task Player_bekommt_immer_genau_eine_Tonspur()
    {
        var dir = Directory.CreateTempSubdirectory("ucut-preview-");
        try
        {
            async Task<string> Make(string name, params string[] titles)
            {
                var file = Path.Combine(dir.FullName, name);
                List<string> args = ["-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=180x320:d=1"];
                foreach (var _ in titles)
                {
                    args.AddRange(["-f", "lavfi", "-i", "sine=duration=1"]);
                }

                args.AddRange(["-map", "0:v"]);
                for (var i = 0; i < titles.Length; i++)
                {
                    args.AddRange(["-map", $"{i + 1}:a", $"-metadata:s:a:{i}", $"handler_name={titles[i]}"]);
                }

                args.AddRange(["-c:v", "libx264", "-c:a", "aac", file]);
                await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", args);
                return file;
            }

            var ff = new UCut.Media.Ffmpeg("ffmpeg", "ffprobe");
            var cache = Path.Combine(dir.FullName, "cache");
            var single = await Make("single.mp4", "Spiel");
            var p0 = await UCut.Media.PlayerPreview.GetAsync(ff, single, cache); // also a copy: made loud
            Assert.NotEqual(single, p0);
            Assert.Single((await ff.ProbeAsync(p0)).AudioTracks);

            var withMix = await Make("mix.mp4", "Mix (alles)", "Spiel", "Mikro");
            var p1 = await UCut.Media.PlayerPreview.GetAsync(ff, withMix, cache);
            Assert.Single((await ff.ProbeAsync(p1)).AudioTracks);
            Assert.Equal(p1, await UCut.Media.PlayerPreview.GetAsync(ff, withMix, cache));

            var old = await Make("alt.mp4", "Spiel", "Mikro");
            var p2 = await UCut.Media.PlayerPreview.GetAsync(ff, old, cache);
            Assert.Single((await ff.ProbeAsync(p2)).AudioTracks);
            Assert.True((await ff.ReadPcmAsync(p2, 0.2, 0.5, 8000)).Max(v => Math.Abs((int)v)) > 1000);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Reaktions_Zoom_nur_bei_deutlich_lautem_Moment()
    {
        const int rate = 8000;
        // 10 s quiet talking, a scream at 6 s
        var pcm = new short[rate * 10];
        for (var i = 0; i < pcm.Length; i++)
        {
            var t = (double)i / rate;
            var amp = t is > 6 and < 6.8 ? 20000 : 1500;
            pcm[i] = (short)(amp * Math.Sin(2 * Math.PI * 300 * t));
        }

        // skin-coloured patch on the right, lower part of a dark cam picture
        var rgb = new byte[100 * 60 * 3];
        for (var y = 30; y < 50; y++)
        {
            for (var x = 60; x < 80; x++)
            {
                var i = (y * 100 + x) * 3;
                (rgb[i], rgb[i + 1], rgb[i + 2]) = (210, 160, 130);
            }
        }

        var face = ReactionZoom.FindFace(rgb, 100, 60);
        Assert.NotNull(face);
        Assert.InRange(face.Value.X, 0.65, 0.75);
        Assert.InRange(face.Value.Y, 0.6, 0.75);
        Assert.Null(ReactionZoom.FindFace(new byte[100 * 60 * 3], 100, 60));

        var plan = ReactionZoom.Plan(pcm, rate, 10, 0.33);
        Assert.NotNull(plan);
        Assert.InRange(plan.Peak, 5.9, 6.8);
        Assert.Null(ReactionZoom.Plan(pcm, rate, 10, null)); // no cam: style does not fit

        var calm = pcm.Select((v, i) => (short)(1500 * Math.Sin(2 * Math.PI * 300 * i / (double)rate))).ToArray();
        Assert.Null(ReactionZoom.Plan(calm, rate, 10, 0.33));

        var dir = Directory.CreateTempSubdirectory("ucut-reaction-");
        try
        {
            var src = Path.Combine(dir.FullName, "in.mp4");
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", ["-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=360x640:d=10", "-f", "lavfi", "-i", "sine=duration=10",
                "-c:v", "libx264", "-c:a", "aac", "-shortest", src]);
            var outFile = Path.Combine(dir.FullName, "out.mp4");
            var job = new RenderJob(src, outFile, new CutPlan(0, 10, null), 360, 640, null, null, new LogoSettings { Enabled = false }, null, Reaction: plan with { Face = face });
            await UCut.Media.ProcessRunner.RunCheckedAsync("ffmpeg", RenderCommand.Build(job), dir.FullName);
            var info = await new UCut.Media.Ffmpeg("ffmpeg", "ffprobe").ProbeAsync(outFile);
            Assert.Equal((360, 640), (info.Width, info.Height));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Automatische_Logo_Hoehe_ersetzt_die_feste()
    {
        var job = new RenderJob("in.mp4", "out.mp4", new CutPlan(0, 5, null), 1000, 2000, null, "logo.png",
                                new LogoSettings { Cover = null, CenterY = null }, 0.25);
        var graph = RenderCommand.Build(job)[RenderCommand.Build(job).IndexOf("-filter_complex") + 1];
        Assert.Contains("y=500-h/2", graph, StringComparison.Ordinal);
        Assert.DoesNotContain("drawbox", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void Cam_Kante_wird_gefunden()
    {
        // 90x160: textured "cam" on top until row 52, then a calm "game" area.
        const int w = 90, h = 160;
        var px = new byte[w * h];
        var rnd = new Random(1);
        for (var r = 0; r < h; r++)
        {
            for (var c = 0; c < w; c++)
            {
                px[r * w + c] = r <= 52 ? (byte)(30 + rnd.Next(20)) : (byte)(180 + rnd.Next(20));
            }
        }

        var edge = CamEdgeDetector.FindEdge(px, w, h);
        Assert.NotNull(edge);
        Assert.Equal(53.0 / 160, edge.Value, 3);
    }

    [Fact]
    public void Ohne_klare_Kante_kein_Ergebnis()
    {
        const int w = 90, h = 160;
        var px = new byte[w * h];
        new Random(2).NextBytes(px);
        Assert.Null(CamEdgeDetector.FindEdge(px, w, h));
    }

    [Fact]
    public void Logo_sitzt_knapp_ueber_der_Cam_Kante()
    {
        var logo = Path.Combine(AppContext.BaseDirectory, "assets", "uleimon-logo.png");
        Assert.Equal((1992, 552), LogoPlacement.ReadPngSize(logo));
        var y = LogoPlacement.CenterAboveEdge(0.331, logo, 0.33, 910, 1620);
        Assert.InRange(y, 0.29, 0.31);
    }
}
