using System.Globalization;
using System.Text;
using System.Text.Json;
using UCut.Media;
using UCut.Metadata;
using UCut.Transcription;

namespace UCut.Reels;

/// <summary>A finished reel with its storyboard and Ulei's checks.</summary>
public sealed record ReelResult(string Video, string Storyboard, StoryPlan Plan, ReelCheck Check, double LongestPause, IReadOnlyList<string> OpenPoints);

/// <summary>What happened to one raw video: "fertig", "übersprungen" or "fehler".</summary>
public sealed record RawResult(string Status, IReadOnlyList<ReelResult> Reels, string? Reason, string? Note);

/// <summary>
/// Ulei's "Auto-Schnitt": one raw video (1080x1920, cam on top, three sound tracks) becomes up to two story reels in "Fertig",
/// each with a storyboard (.md + stills) in "Storyboards". The raw video itself is only read.
/// </summary>
public sealed class StoryReelBuilder(Ffmpeg ffmpeg, ITranscriber transcriber, Action<string> log, string outputFolder)
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    public delegate Task<StoryAnswer> PlanFunc(string videoName, double duration, IReadOnlyList<ReelWord> words, IReadOnlyList<ContactSheet> sheets, CancellationToken ct);

    /// <summary>Plans the story (Claude). Tests put a fixed plan here.</summary>
    public PlanFunc? Planner { get; set; }

    public string Game { get; set; } = "";

    /// <summary>Own sound effects (off since 2026-12-25, Ulei's wish).</summary>
    public bool Sounds { get; set; }

    /// <summary>Only silences longer than this are cut out.</summary>
    public double CutSilenceOver { get; set; } = 1.5;

    public string FinishedFolder => Path.Combine(outputFolder, "Fertig");

    public string StoryboardFolder => Path.Combine(outputFolder, "Storyboards");

    public const double LevelStep = 0.02;
    public const double HookSeconds = 3;

    /// <summary>Why the video does not have Ulei's Backtrack format, or null when it does.</summary>
    public static string? FormatProblem(VideoInfo info)
    {
        if (info.Width != 1080 || info.Height != 1920)
        {
            return $"Das Video ist {info.Width}x{info.Height}. Erwartet ist 1080x1920 (Hochformat mit Facecam oben, Overlay, Gameplay unten).";
        }

        return info.AudioTracks.Count < 2
            ? $"Das Video hat {info.AudioTracks.Count} Tonspur(en). Erwartet sind 3: Mikro, Voice-Chat, Spiel."
            : null;
    }

    public async Task<RawResult> BuildAsync(string video, IProgress<string>? step = null, CancellationToken ct = default)
    {
        var name = Path.GetFileNameWithoutExtension(video);
        Directory.CreateDirectory(StoryboardFolder);
        var info = await ffmpeg.ProbeAsync(video, ct).ConfigureAwait(false);
        if (FormatProblem(info) is { } problem)
        {
            log($"  {problem} Übersprungen.");
            return new RawResult("übersprungen", [], problem, await WriteNoteAsync(name, problem, ct).ConfigureAwait(false));
        }

        var work = Directory.CreateTempSubdirectory("uclip-reel-");
        try
        {
            step?.Report("Transkript (Mikro und Voice-Chat getrennt)");
            var (words, levels) = await ListenAsync(video, info, work.FullName, ct).ConfigureAwait(false);
            log($"  {words.Count(w => w.Speaker == Speaker.Ich)} Wörter von dir, {words.Count(w => w.Speaker == Speaker.Vc)} aus dem Voice-Chat.");

            step?.Report("Claude sucht die Story");
            var sheets = await ContactSheetsAsync(video, info.DurationSeconds, work.FullName, ct).ConfigureAwait(false);
            var answer = await PlanAsync(Path.GetFileName(video), info.DurationSeconds, words, levels, sheets, ct).ConfigureAwait(false);
            if (answer.Reels.Count == 0)
            {
                var reason = answer.SkipReason ?? "Claude hat keine Story gefunden.";
                log($"  Keine Story: {reason}");
                return new RawResult("übersprungen", [], reason, await WriteNoteAsync(name, reason, ct).ConfigureAwait(false));
            }

            var results = new List<ReelResult>();
            for (var i = 0; i < answer.Reels.Count; i++)
            {
                step?.Report(answer.Reels.Count > 1 ? $"Reel {i + 1} von {answer.Reels.Count} bauen" : "Reel bauen");
                results.Add(await RenderAsync(video, info, answer.Reels[i], words, levels, i + 1, answer.Reels.Count, work.FullName, ct).ConfigureAwait(false));
            }

            return new RawResult("fertig", results, null, null);
        }
        finally
        {
            try
            {
                work.Delete(true);
            }
            catch (IOException)
            {
                // temp only
            }
        }
    }

    /// <summary>Who planned it: Claude (key or Claude Code), and without Claude or when it fails (limit reached) the simple planner.</summary>
    private async Task<StoryAnswer> PlanAsync(string videoName, double duration, List<ReelWord> words, List<double> levels, List<ContactSheet> sheets, CancellationToken ct)
    {
        if (Planner is not null)
        {
            try
            {
                var answer = await Planner(videoName, duration, words, sheets, ct).ConfigureAwait(false);
                foreach (var r in answer.Reels)
                {
                    r.PlannedBy = PlannerName;
                }

                return answer;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or InvalidDataException or IOException
                                       or JsonException or HttpRequestException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                log($"  {PlannerName} ging nicht ({ex.Message}). UClip sucht die Story jetzt ohne KI.");
            }
        }
        else
        {
            log("  Kein Claude da (weder Schlüssel noch Claude Code): UClip sucht die Story ohne KI.");
        }

        var simple = SimpleStoryPlanner.Plan(videoName, duration, words, levels, LevelStep);
        foreach (var r in simple.Reels)
        {
            r.PlannedBy = "ohne KI (lauteste Stelle)";
        }

        return simple;
    }

    /// <summary>Name of <see cref="Planner"/> for the log and the storyboard.</summary>
    public string PlannerName { get; set; } = "Claude";

    /// <summary>Writes text as UTF-8 without halves of emoji (those made File.WriteAllText throw).</summary>
    private static Task WriteTextAsync(string path, string text, CancellationToken ct) =>
        File.WriteAllTextAsync(path, UCut.Captions.TextFit.Clean(text), ct);

    private async Task<string> WriteNoteAsync(string name, string reason, CancellationToken ct)
    {
        Directory.CreateDirectory(StoryboardFolder);
        var path = Path.Combine(StoryboardFolder, $"{name}_HINWEIS.md");
        await WriteTextAsync(path, $"# {name}: kein Reel\n\n{reason}\n\nDas Rohvideo wurde nicht verändert.\n", ct).ConfigureAwait(false);
        return path;
    }

    /// <summary>Words of the mic (track 1) and the voice chat (track 2), and the voice loudness of both together.</summary>
    public async Task<(List<ReelWord> Words, List<double> Levels)> ListenAsync(string video, VideoInfo info, string work, CancellationToken ct)
    {
        var words = new List<ReelWord>();
        foreach (var (track, speaker) in new[] { (0, Speaker.Ich), (1, Speaker.Vc) })
        {
            var wav = Path.Combine(work, $"spur{track}.wav");
            await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath,
                ["-v", "error", "-y", "-i", video, "-map", $"0:a:{track}", "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav], ct: ct).ConfigureAwait(false);
            var t = await transcriber.TranscribeAsync(wav, ct).ConfigureAwait(false);
            words.AddRange(t.Words.Select(w => new ReelWord(w.Text, w.Start, w.End, speaker)));
            File.Delete(wav);
        }

        var raw = Path.Combine(work, "stimme.raw");
        await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath,
            ["-v", "error", "-y", "-i", video, "-filter_complex", "[0:a:0][0:a:1]amix=inputs=2:normalize=0[a]", "-map", "[a]",
             "-ac", "1", "-ar", "8000", "-f", "s16le", raw], ct: ct).ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(raw, ct).ConfigureAwait(false);
        var pcm = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, pcm, 0, pcm.Length * 2);
        File.Delete(raw);
        return (words.OrderBy(w => w.Start).ToList(), PauseCutter.Levels(pcm, 8000, LevelStep));
    }

    /// <summary>Contact sheets of the facecam (about every second) and of the gameplay (half as often), 100 stills each.</summary>
    public async Task<List<ContactSheet>> ContactSheetsAsync(string video, double duration, string work, CancellationToken ct)
    {
        var sheets = new List<ContactSheet>();
        var every = Math.Max(1, Math.Ceiling(duration / 200));
        foreach (var (what, crop, tile, step) in new[]
        {
            ("Facecam", $"crop=1080:{ReelRenderer.CamHeight}:0:0", "160:112", every),
            ("Gameplay", $"crop=1080:{1920 - ReelRenderer.GameTop}:0:{ReelRenderer.GameTop}", "120:104", every * 2),
        })
        {
            var prefix = what.ToLowerInvariant();
            await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath,
                ["-v", "error", "-y", "-i", video, "-vf", $"fps={(1 / step).ToString("0.######", Ci)},{crop},scale={tile},tile=10x10", "-q:v", "4", Path.Combine(work, $"{prefix}_%02d.jpg")], ct: ct).ConfigureAwait(false);
            var files = Directory.GetFiles(work, $"{prefix}_*.jpg").Order(StringComparer.Ordinal).ToList();
            for (var i = 0; i < files.Count; i++)
            {
                sheets.Add(new ContactSheet(files[i], $"{what} {i + 1}/{files.Count}", i * 100 * step, step, 10));
            }
        }

        return sheets;
    }

    /// <summary>Moves range edges that fall inside a word to the edge of that word, so no word is cut.</summary>
    public static List<TimeSpanRange> SnapToWords(IReadOnlyList<TimeSpanRange> ranges, IReadOnlyList<ReelWord> words)
    {
        var result = new List<TimeSpanRange>();
        foreach (var r in ranges.OrderBy(r => r.Start))
        {
            var start = words.FirstOrDefault(w => w.Start < r.Start && w.End > r.Start)?.Start ?? r.Start;
            var end = words.FirstOrDefault(w => w.Start < r.End && w.End > r.End)?.End ?? r.End;
            if (result.Count > 0 && start <= result[^1].End)
            {
                result[^1] = new TimeSpanRange(result[^1].Start, Math.Max(result[^1].End, end));
            }
            else
            {
                result.Add(new TimeSpanRange(start, end));
            }
        }

        return result;
    }

    /// <summary>The words that are in the reel, in reel time, with caption_skip and the fixes applied.</summary>
    public static List<ReelWord> ReelWords(IReadOnlyList<ReelPiece> pieces, IReadOnlyList<ReelWord> words, StoryPlan plan)
    {
        var result = new List<ReelWord>();
        foreach (var w in words)
        {
            var mid = (w.Start + w.End) / 2;
            if (plan.CaptionSkip.Any(s => s.Contains(mid)) || PauseCutter.ToReel(pieces, mid) is null)
            {
                continue;
            }

            var start = PauseCutter.ToReelNearest(pieces, w.Start) ?? 0;
            var end = PauseCutter.ToReel(pieces, w.End) ?? (start + (w.End - w.Start));
            result.Add(new ReelWord(ReelAss.Fix(w.Text, plan.CaptionFix), start, Math.Max(start + 0.05, end), w.Speaker));
        }

        return result;
    }

    /// <summary>Effects from source time to reel time: punch-ins 0.5-3 s and never overlapping.</summary>
    public static ReelEdit MapEdit(IReadOnlyList<ReelPiece> pieces, StoryPlan plan)
    {
        var seconds = pieces.Count == 0 ? 0 : pieces[^1].ReelEnd;
        var punch = new List<(double Start, double End, bool Shake)>();
        foreach (var b in plan.Big.OrderBy(b => b.Start))
        {
            if (PauseCutter.RangeToReel(pieces, b.Start, b.End) is not var (s, e))
            {
                continue;
            }

            e = Math.Min(seconds, Math.Clamp(e, s + 0.5, s + 3));
            if (punch.Count > 0 && s < punch[^1].End)
            {
                s = punch[^1].End;
            }

            if (e - s >= 0.4)
            {
                punch.Add((s, e, b.Shake));
            }
        }

        var zoom = plan.SlowZoom.Select(z => PauseCutter.RangeToReel(pieces, z.Start, z.End)).OfType<(double, double)>().Take(2).ToList();
        var sfx = plan.Sfx.Select(x => (x.Kind, Time: PauseCutter.ToReelNearest(pieces, x.Time))).Where(x => x.Time is not null).Select(x => (x.Kind, x.Time!.Value)).ToList();
        return new ReelEdit(pieces, punch.Take(3).ToList(), zoom, sfx, plan.ReplaceGameplay);
    }

    /// <summary>A short, file-name safe title: words joined with "_", at most about 40 characters.</summary>
    public static string ShortTitle(string title)
    {
        var words = new string(title.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            if (sb.Length > 0 && sb.Length + w.Length + 1 > 40)
            {
                break;
            }

            sb.Append(sb.Length > 0 ? "_" : "").Append(w);
        }

        return sb.Length > 0 ? sb.ToString() : "Story";
    }

    /// <summary>ULEI_&lt;Kurztitel&gt;_Reel.mp4 in the folder; an existing file is never overwritten (_2, _3 …).</summary>
    public static string FreeName(string folder, string title, int part, int parts)
    {
        var stem = $"ULEI_{ShortTitle(title)}{(parts > 1 ? $"_Teil{part}" : "")}_Reel";
        var path = Path.Combine(folder, stem + ".mp4");
        for (var n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(folder, $"{stem}_{n}.mp4");
        }

        return path;
    }

    private async Task<string> RunAsync(IEnumerable<string> args, string? cwd, CancellationToken ct) =>
        (await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath, args, cwd, ct).ConfigureAwait(false)).StdErr;

    public async Task<ReelResult> RenderAsync(string video, VideoInfo info, StoryPlan plan, IReadOnlyList<ReelWord> words, IReadOnlyList<double> levels,
                                              int part, int parts, string work, CancellationToken ct)
    {
        var open = new List<string>();
        var ranges = SnapToWords(plan.Ranges, words);
        var fps = info.FrameRate > 1 ? info.FrameRate : 60;
        var pieces = ReelRenderer.OnFrames(PauseCutter.Cut(ranges, words, levels, LevelStep, CutSilenceOver), fps);
        if (pieces.Count == 0)
        {
            throw new InvalidDataException("In den gewählten Stellen ist nichts zu hören. Kein Reel.");
        }

        var edit = MapEdit(pieces, plan) with { Sounds = Sounds };
        var seconds = edit.Seconds;
        log(string.Create(Ci, $"  Reel {part}: „{plan.Title}“, {pieces.Count} Stücke, {seconds:0.0} s Story + {ReelAss.EndCardSeconds:0} s Endkarte"));
        if (seconds > 50)
        {
            open.Add(string.Create(Ci, $"Story ist {seconds:0.0} s lang (Ziel 18-35 s, höchstens 50 s)."));
        }
        else if (seconds < 18)
        {
            open.Add(string.Create(Ci, $"Story ist nur {seconds:0.0} s lang (Ziel 18-35 s)."));
        }

        var reelWords = ReelWords(pieces, words, plan);
        var pointe = plan.Pointe.Select(p => (Time: PauseCutter.ToReelNearest(pieces, p.Start), p.Text)).Where(p => p.Time is not null).Select(p => (p.Time!.Value, p.Text)).ToList();
        if (pointe.Count > 0 && pointe[0].Value < seconds * 0.7)
        {
            open.Add(string.Create(Ci, $"Pointe liegt bei {pointe[0].Value:0.0} s, also nicht in den letzten 30 % (ab {seconds * 0.7:0.0} s)."));
        }

        var ass = ReelAss.Build(plan, ReelAss.Captions(reelWords, seconds), pointe, seconds, HookSeconds, info.Width, info.Height);
        await WriteTextAsync(Path.Combine(work, "reel.ass"), ass, ct).ConfigureAwait(false);

        var condensed = Path.Combine(work, "story.mkv");
        await CondenseAsync(video, info, pieces, plan.ReplaceGameplay, work, condensed, ct).ConfigureAwait(false);
        var effects = Path.Combine(work, "effekte.mkv");
        await RunAsync(ReelRenderer.EffectsArgs(condensed, edit, "reel.ass", info.Width, info.Height, info.FrameRate, effects), work, ct).ConfigureAwait(false);

        // loudness: -14 LUFS, true peak at most -1 dB; up to three tries
        var source = effects;
        var normalized = Path.Combine(work, "reel.mp4");
        (double Lufs, double TruePeak) loud = (double.NaN, double.NaN);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var measured = ReelRenderer.ParseLoudnorm(await RunAsync(ReelRenderer.MeasureArgs(source), null, ct).ConfigureAwait(false));
            var target = Path.Combine(work, $"reel{attempt}.mp4");
            await RunAsync(ReelRenderer.NormalizeArgs(source, measured, target), null, ct).ConfigureAwait(false);
            loud = ReelRenderer.ParseEbur128Summary(await RunAsync(["-hide_banner", "-nostats", "-i", target, "-map", "0:a", "-af", "ebur128=peak=true", "-f", "null", "-"], null, ct).ConfigureAwait(false));
            File.Move(target, normalized, true);
            if (Math.Abs(loud.Lufs + 14) <= 0.5 && loud.TruePeak <= -1.0)
            {
                break;
            }

            if (attempt == 3)
            {
                open.Add(string.Create(Ci, $"Lautheit nach 3 Versuchen {loud.Lufs:0.0} LUFS / True Peak {loud.TruePeak:0.0} dB (Ziel -14 ±0,5 / ≤ -1,0)."));
            }

            source = Path.Combine(work, $"quelle{attempt}.mp4");
            File.Copy(normalized, source, true);
        }

        var outInfo = await ffmpeg.ProbeAsync(normalized, ct).ConfigureAwait(false);
        var check = new ReelCheck(loud.Lufs, loud.TruePeak, outInfo.Width, outInfo.Height, outInfo.FrameRate, outInfo.DurationSeconds);
        if (check.Width != 1080 || check.Height != 1920 || Math.Abs(check.Fps - 60) > 0.5)
        {
            open.Add(string.Create(Ci, $"Bild ist {check.Width}x{check.Height} mit {check.Fps:0.##} fps (Ziel 1080x1920, 60 fps)."));
        }

        var pause = PauseCutter.LongestSilence(pieces, words, levels, LevelStep);
        if (pause > CutSilenceOver + 0.5 + LevelStep)
        {
            open.Add(string.Create(Ci, $"Längste stille Stelle im Reel: {pause:0.00} s (geschnitten wird ab {CutSilenceOver:0.0} s Stille)."));
        }

        Directory.CreateDirectory(FinishedFolder);
        var final = FreeName(FinishedFolder, plan.Title, part, parts);
        var stem = Path.GetFileNameWithoutExtension(final);
        var meta = Metadata(final, video, plan, reelWords, check.Seconds);
        await VideoTags.WriteAsync(ffmpeg.FfmpegPath, normalized, meta, ct).ConfigureAwait(false);
        FileRetry.Move(normalized, final);
        meta.Save(Path.ChangeExtension(final, ".json"));

        // storyboard: plan as config, stills from the finished reel, the table
        var config = Path.Combine(StoryboardFolder, $"{stem}_config.json");
        await WriteTextAsync(config, JsonSerializer.Serialize(plan, ClipMetadata.JsonOptions), ct).ConfigureAwait(false);
        var sections = Sections(pieces, ranges, plan, edit, words);
        var jpg = Path.Combine(StoryboardFolder, $"{stem}_Storyboard.jpg");
        await StillsAsync(final, sections.Select(s => (s.ReelStart + s.ReelEnd) / 2).Append(seconds + 1.5).ToList(), jpg, work, ct).ConfigureAwait(false);
        var md = Path.Combine(StoryboardFolder, $"{stem}_Storyboard.md");
        await WriteTextAsync(md, Storyboard(Path.GetFileName(video), final, plan, sections, check, pause, open), ct).ConfigureAwait(false);
        log($"  Fertig: {Path.GetFileName(final)} ({check.Lufs:0.0} LUFS, {check.Width}x{check.Height}, {check.Fps:0.#} fps)");
        foreach (var o in open)
        {
            log($"  Offen: {o}");
        }

        return new ReelResult(final, md, plan, check, pause, open);
    }

    /// <summary>Every kept piece on its own, then joined without encoding again.</summary>
    private async Task CondenseAsync(string video, VideoInfo info, List<ReelPiece> pieces, ReplaceGameplay? replace, string work, string output, CancellationToken ct)
    {
        var list = new StringBuilder();
        var broll = replace?.BrollStart ?? 0;
        for (var i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            double? b = null;
            if (replace is not null && p.In < replace.Before)
            {
                b = broll;
                broll += p.Seconds;
            }

            var file = Path.Combine(work, $"stueck_{i:000}.mkv");
            await RunAsync(ReelRenderer.PieceArgs(video, info.AudioTracks.Count, p, b, info.Width, info.Height, file), null, ct).ConfigureAwait(false);
            list.Append("file '").Append(file.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
        }

        var listFile = Path.Combine(work, "stuecke.txt");
        await WriteTextAsync(listFile, list.ToString(), ct).ConfigureAwait(false);
        await RunAsync(["-v", "error", "-y", "-f", "concat", "-safe", "0", "-i", listFile, "-map", "0", "-c", "copy", output], null, ct).ConfigureAwait(false);
        foreach (var f in Directory.GetFiles(work, "stueck_*.mkv"))
        {
            File.Delete(f);
        }
    }

    private ClipMetadata Metadata(string final, string video, StoryPlan plan, IReadOnlyList<ReelWord> reelWords, double seconds)
    {
        var tags = plan.Hashtags.Select(h => h.TrimStart('#')).Where(h => h.Length > 0).ToList();
        var hashtags = string.Join(' ', tags.Select(t => "#" + t));
        return new ClipMetadata
        {
            Video = Path.GetFileName(final),
            SourceFile = video,
            CreatedAt = DateTimeOffset.Now,
            Game = Game,
            GameSource = "Story-Reel",
            DurationSeconds = Math.Round(seconds, 2),
            CutNote = "Story-Reel: " + plan.Story,
            Transcript = string.Join(' ', reelWords.Select(w => w.Text)),
            TextSource = "Story-Reel (Claude)",
            ScreenHook = plan.HookText + (plan.Emoji.Length > 0 ? " " + plan.Emoji : ""),
            ScreenHookSet = true,
            TikTok = new TikTokInfo { Caption = $"{plan.Title} {hashtags}".Trim() },
            YouTube = new YouTubeInfo { Title = plan.Title, Description = plan.Story, Tags = tags },
            Instagram = new InstagramInfo { Caption = $"{plan.Title} {hashtags}".Trim() },
        };
    }

    /// <summary>One storyboard row: a story range as it ended up in the reel.</summary>
    public sealed record Section(double ReelStart, double ReelEnd, double SourceStart, double SourceEnd, string Text, string Picture, string Sound);

    internal static List<Section> Sections(IReadOnlyList<ReelPiece> pieces, IReadOnlyList<TimeSpanRange> ranges, StoryPlan plan, ReelEdit edit, IReadOnlyList<ReelWord> words)
    {
        var list = new List<Section>();
        foreach (var r in ranges)
        {
            if (PauseCutter.RangeToReel(pieces, r.Start, r.End) is not var (a, b))
            {
                continue;
            }

            var text = string.Join(' ', words.Where(w => w.Start >= r.Start && w.End <= r.End + 0.05)
                                              .Select(w => (w.Speaker == Speaker.Vc ? "🎧" : "") + ReelAss.Fix(w.Text, plan.CaptionFix)));
            var pic = new List<string>();
            pic.AddRange(edit.Punch.Where(p => p.Start < b && p.End > a).Select(p => string.Create(Ci, $"Punch-in {p.Start:0.0}-{p.End:0.0} s{(p.Shake ? " mit Shake" : "")}")));
            pic.AddRange(edit.SlowZoom.Where(z => z.Start < b && z.End > a).Select(z => string.Create(Ci, $"Slow-Zoom {z.Start:0.0}-{z.End:0.0} s")));
            if (plan.ReplaceGameplay is { } rg && r.Start < rg.Before)
            {
                pic.Add(string.Create(Ci, $"Gameplay ersetzt (ab Quelle {StoryPlanJson.Time(rg.BrollStart)})"));
            }

            if (a < 0.01)
            {
                pic.Add($"Hook: {plan.HookText} {plan.Emoji}");
            }

            var sound = ReelRenderer.AllSfx(edit).Where(s => s.Start >= a - 0.01 && s.Start < b).Select(s => string.Create(Ci, $"{s.Kind} {s.Start:0.0} s")).ToList();
            list.Add(new Section(a, b, r.Start, r.End, text.Length > 160 ? UCut.Captions.TextFit.Cut(text, 160) + " …" : text, pic.Count > 0 ? string.Join("; ", pic) : "Originalbild", sound.Count > 0 ? string.Join(", ", sound) : "-"));
        }

        return list;
    }

    private async Task StillsAsync(string reel, List<double> times, string jpg, string work, CancellationToken ct)
    {
        for (var i = 0; i < times.Count; i++)
        {
            await RunAsync(["-v", "error", "-y", "-ss", times[i].ToString("0.###", Ci), "-i", reel, "-frames:v", "1", "-vf", "scale=270:480", "-q:v", "3",
                            Path.Combine(work, $"bild_{i:00}.jpg")], null, ct).ConfigureAwait(false);
        }

        var cols = Math.Min(6, times.Count);
        var rows = (times.Count + cols - 1) / cols;
        await RunAsync(["-v", "error", "-y", "-start_number", "0", "-i", Path.Combine(work, "bild_%02d.jpg"), "-vf", $"tile={cols}x{rows}:padding=8:margin=8:color=0x16181D",
                        "-frames:v", "1", "-q:v", "3", jpg], null, ct).ConfigureAwait(false);
        foreach (var f in Directory.GetFiles(work, "bild_*.jpg"))
        {
            File.Delete(f);
        }
    }

    internal static string Storyboard(string source, string reel, StoryPlan plan, IReadOnlyList<Section> sections, ReelCheck check, double pause, IReadOnlyList<string> open)
    {
        static string Cell(string s) => s.Replace("|", "/", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        var sb = new StringBuilder();
        sb.AppendLine(Ci, $"# {plan.Title}");
        sb.AppendLine();
        sb.AppendLine(Ci, $"**Status:** {(open.Count == 0 ? "fertig, alle Prüfungen bestanden" : "fertig, mit offenen Punkten")}  ");
        sb.AppendLine(Ci, $"**Quelle:** {source}  ");
        sb.AppendLine(Ci, $"**Reel:** {Path.GetFileName(reel)}  ");
        sb.AppendLine(Ci, $"**Hook:** {plan.HookText} {plan.Emoji}  ");
        sb.AppendLine(Ci, $"**Story gewählt von:** {plan.PlannedBy}");
        sb.AppendLine();
        sb.AppendLine("## Story");
        sb.AppendLine(plan.Story);
        sb.AppendLine();
        sb.AppendLine("## Abschnitte");
        sb.AppendLine("| Reel-Zeit | Quellzeit | Ton/Text | Bild & Bewegung | Sound |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var s in sections)
        {
            sb.AppendLine(Ci, $"| {StoryPlanJson.Time(s.ReelStart)}-{StoryPlanJson.Time(s.ReelEnd)} | {StoryPlanJson.Time(s.SourceStart)}-{StoryPlanJson.Time(s.SourceEnd)} | {Cell(s.Text)} | {Cell(s.Picture)} | {Cell(s.Sound)} |");
        }

        var end = check.Seconds - ReelAss.EndCardSeconds;
        sb.AppendLine(Ci, $"| {StoryPlanJson.Time(end)}-{StoryPlanJson.Time(check.Seconds)} | - | Endkarte ULEIMON, Twitch/YouTube „Uleimon“ | Endkarte | accent |");
        sb.AppendLine();
        sb.AppendLine("## Messwerte");
        sb.AppendLine(Ci, $"- Länge: {check.Seconds:0.0} s (Story {end:0.0} s + {ReelAss.EndCardSeconds:0} s Endkarte)");
        sb.AppendLine(Ci, $"- Lautheit: {check.Lufs:0.0} LUFS, True Peak {check.TruePeak:0.0} dB {(check.LoudnessOk ? "✔" : "✘")}");
        sb.AppendLine(Ci, $"- Bild: {check.Width}x{check.Height}, {check.Fps:0.##} fps");
        sb.AppendLine(Ci, $"- Längste Pause: {pause:0.00} s");
        sb.AppendLine();
        sb.AppendLine("## Nicht genutzte Momente");
        sb.AppendLine(plan.Unused.Count == 0 ? "- keine" : string.Join('\n', plan.Unused.Select(u => "- " + u)));
        sb.AppendLine();
        sb.AppendLine("## Offene Punkte");
        sb.AppendLine(open.Count == 0 ? "- keine" : string.Join('\n', open.Select(o => "- " + o)));
        return sb.ToString();
    }
}
