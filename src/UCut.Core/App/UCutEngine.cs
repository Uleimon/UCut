using System.Collections.Concurrent;
using UCut.Analysis;
using UCut.Games;
using UCut.Media;
using UCut.Pipeline;
using UCut.Settings;
using UCut.Transcription;
using UCut.Twitch;

namespace UCut.App;

public sealed record BatchProgress(int Done, int Total, string Current);

public sealed record BatchResult(int Done, int Failed, bool Cancelled)
{
    /// <summary>Set when the job did not start because something else holds the lock (story reels).</summary>
    public string? Blocked { get; init; }
}

public sealed record TwitchSearchResult(IReadOnlyList<ClipCandidate> Candidates, int Found, int AlreadyLoaded);

/// <summary>What is installed and set up; shown on the start page.</summary>
public sealed record ToolCheck(bool Ffmpeg, bool YtDlp, bool Twitch, bool Claude, bool WatchFolder);

/// <summary>
/// Everything UCut can do, for the window and the command line: process files, watch the Aitum folder,
/// search and load old Twitch clips. One engine per loaded settings file.
/// </summary>
public sealed class UCutEngine : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ITranscriber _transcriber;

    public UCutEngine(UCutSettings settings, RunLog log, HttpClient? http = null, ITranscriber? transcriber = null, IClipWriter? writer = null)
    {
        if (string.IsNullOrWhiteSpace(settings.OutputFolder))
        {
            throw new InvalidDataException("outputFolder ist in den Einstellungen nicht gesetzt.");
        }

        Settings = settings;
        Log = log;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient();
        Directory.CreateDirectory(settings.OutputFolder);
        log.FilePath = Path.Combine(settings.OutputFolder, LogFileName);

        Gentle.FullPowerWhenIdle = settings.Whisper.FullPowerWhenIdle;
        Gentle.IdleAfter = TimeSpan.FromMinutes(Math.Max(1, settings.Whisper.IdleMinutes));
        Ffmpeg = new Ffmpeg(settings.FfmpegPath, settings.FfprobePath);
        writer ??= !settings.Writer.UseClaude ? new TemplateClipWriter()
            : ClaudeClipWriter.IsAvailable ? new ClaudeClipWriter(settings.Writer.Model)
            : settings.Writer.UseClaudeCode && ClaudeCode.Find() is { } cc ? new ClaudeCodeClipWriter(cc)
            : new TemplateClipWriter();
        UsesClaude = writer is not TemplateClipWriter;
        _transcriber = transcriber ?? (WhisperWorker.ExecutablePath is { } worker
            ? new IsolatedTranscriber(settings.Whisper, worker, log.Write)
            : new WhisperTranscriber(settings.Whisper, log.Write));
        Pipeline = new ClipPipeline(settings, Ffmpeg, _transcriber, writer, log.Write)
        {
            Trends = writer is ClaudeClipWriter && settings.Writer.TrendHashtags
                ? new ClaudeTrendHashtags(settings.Writer.Model, ClaudeTrendHashtags.DefaultPath(settings.OutputFolder))
                : null,
        };
        Twitch = new TwitchApi(settings.Games, _http);
        Games = new GameDetector(settings.Games, [new TwitchGameSource(settings.Games, _http), new ProcessGameSource(settings.Games)], log.Write);
    }

    public const string LogFileName = "UCut-Protokoll.txt";

    public UCutSettings Settings { get; }
    public RunLog Log { get; }
    public Ffmpeg Ffmpeg { get; }
    public ClipPipeline Pipeline { get; }
    public GameDetector Games { get; }
    public TwitchApi Twitch { get; }

    /// <summary>Upload to TikTok/YouTube/Instagram; accounts.json next to settings.json.</summary>
    public UCut.Upload.UploadService Uploads => _uploads ??= new UCut.Upload.UploadService(
        Settings.Upload, new UCut.Upload.AccountStore(UCut.Upload.AccountStore.DefaultPath()), Log);

    private UCut.Upload.UploadService? _uploads;
    public bool UsesClaude { get; }

    /// <summary>Raised after each finished clip (library refresh).</summary>
    public event Action<ClipResult>? ClipFinished;

    /// <summary>Settings file; created with sensible defaults (Videos\Aitum Vertical, Videos\UCut, channel uleimon) if missing.</summary>
    public static UCutSettings LoadOrCreateSettings(string path, out bool created)
    {
        created = !File.Exists(path);
        if (created)
        {
            SettingsStore.Save(DefaultSettings(), path);
        }

        return SettingsStore.Load(path);
    }

    public static UCutSettings DefaultSettings()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
        {
            videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        }

        return new UCutSettings
        {
            WatchFolder = Path.Combine(videos, "Aitum Vertical"),
            OutputFolder = Path.Combine(videos, "UCut"),
            Games = new GameSettings { TwitchChannel = "uleimon" },
        };
    }

    public async Task<ToolCheck> CheckToolsAsync(CancellationToken ct = default) => new(
        await CanRunAsync(Settings.FfmpegPath, "-version", ct).ConfigureAwait(false),
        await CanRunAsync(Settings.TwitchClips.YtDlpPath, "--version", ct).ConfigureAwait(false),
        Twitch.IsConfigured,
        UsesClaude,
        Directory.Exists(Settings.WatchFolder));

    private static async Task<bool> CanRunAsync(string exe, string arg, CancellationToken ct)
    {
        try
        {
            return (await ProcessRunner.RunAsync(exe, [arg], null, ct).ConfigureAwait(false)).ExitCode == 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Own clips (files or folders): cut, captions, logo, texts. Errors of one clip do not stop the others.</summary>
    public async Task<BatchResult> ProcessFilesAsync(IEnumerable<string> inputs, string? gameOverride, IProgress<BatchProgress>? progress = null, CancellationToken ct = default) =>
        await ProcessFilesAsync(inputs, gameOverride, false, progress, ct).ConfigureAwait(false);

    /// <summary><paramref name="keepOriginal"/> = "Unverändert lassen": videos are only copied and get title and hashtags.</summary>
    public async Task<BatchResult> ProcessFilesAsync(IEnumerable<string> inputs, string? gameOverride, bool keepOriginal, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var files = ClipImport.Collect(inputs, out var missing);
        foreach (var m in missing)
        {
            Log.Write($"Nicht gefunden oder kein Video: {m}");
        }

        Log.Write($"{files.Count} Clip(s) werden verarbeitet.");
        var done = 0;
        var failed = 0;
        foreach (var file in files)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            progress?.Report(new BatchProgress(done + failed, files.Count, Path.GetFileName(file)));
            try
            {
                var game = await ClipImport.ChooseGameAsync(file, gameOverride, Settings.Games, Games, DateTime.Now, GameAround).ConfigureAwait(false);
                // Not inside ?.Invoke(...): without a listener the clip would not be made at all.
                var options = keepOriginal
                    ? (Instant(Settings.Whisper.InstantImport) ?? new ProcessOptions()) with { KeepOriginal = true }
                    : Instant(Settings.Whisper.InstantImport);
                var finished = await Pipeline.ProcessAsync(file, game, null, options, ct).ConfigureAwait(false);
                ClipFinished?.Invoke(finished);
                done++;
            }
            catch (Exception ex) when (IsClipError(ex, ct))
            {
                failed++;
                Log.Write($"Fehler bei {Path.GetFileName(file)}: {ex.Message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }

        return Finish(done, failed, files.Count, ct, progress);
    }

    /// <summary>
    /// Long video (stream recording, VOD): finds the best moments by sound (laughs, screams), optionally lets Claude pick
    /// the ones that fit <paramref name="wish"/>, cuts each out (kept in "_Lange-Videos") and makes a normal clip from it.
    /// </summary>
    public async Task<BatchResult> ClipsFromLongVideoAsync(string video, string? wish, int max, string? gameOverride, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        max = Math.Clamp(max, 1, 30);
        var info = await Ffmpeg.ProbeAsync(video, ct).ConfigureAwait(false);
        if (!info.HasAudio)
        {
            throw new InvalidDataException("Das Video hat keinen Ton. Momente findet UClip über Lachen und laute Stellen.");
        }

        Log.Write($"Langes Video: {Path.GetFileName(video)} ({TimeSpan.FromSeconds(info.DurationSeconds):h\\:mm\\:ss}), Ton wird nach Lachern und lauten Stellen durchsucht ...");
        const double chunk = 600;
        const int rate = 8000;
        var raw = new List<Moment>();
        var chunks = (int)Math.Ceiling(info.DurationSeconds / chunk);
        for (var i = 0; i < chunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new BatchProgress(i, chunks + max, $"Ton durchsuchen {i * 10}-{Math.Min(info.DurationSeconds / 60, (i + 1) * 10):0} min"));
            var pcm = await Ffmpeg.ReadPcmAsync(video, i * chunk, Math.Min(chunk, info.DurationSeconds - i * chunk), rate, info.AudioTracks.Count, ct).ConfigureAwait(false);
            raw.AddRange(MomentFinder.Scan(pcm, rate, i * chunk));
        }

        var useClaude = !string.IsNullOrWhiteSpace(wish) && ClaudeClipWriter.IsAvailable;
        if (!string.IsNullOrWhiteSpace(wish) && !useClaude)
        {
            Log.Write("Wunsch wird ignoriert: dafür braucht UClip den Claude-Schlüssel (Einstellungen). Es werden die lautesten/lustigsten Stellen genommen.");
        }

        var moments = MomentFinder.Pick(raw, info.DurationSeconds, useClaude ? Math.Min(20, max * 3) : max);
        Log.Write($"{moments.Count} Kandidaten gefunden.");
        var game = await ClipImport.ChooseGameAsync(video, gameOverride, Settings.Games, Games, DateTime.Now, GameAround).ConfigureAwait(false);
        var folder = Path.Combine(Settings.OutputFolder, "_Lange-Videos", Path.GetFileNameWithoutExtension(video));
        Directory.CreateDirectory(folder);

        if (useClaude && moments.Count > 0)
        {
            try
            {
                var frames = new List<IReadOnlyList<string>>();
                for (var i = 0; i < moments.Count; i++)
                {
                    var f = Directory.CreateDirectory(Path.Combine(folder, ".bilder", i.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
                    frames.Add(await Ffmpeg.ExtractFramesAsync(video, Math.Max(0, moments[i].Peak - 6), 9, 3, f, 384, ct).ConfigureAwait(false));
                }

                var picks = await new ClaudeMomentPicker(Settings.Writer.Model).RankAsync(wish!.Trim(), game.FolderName, moments, frames, max, ct).ConfigureAwait(false);
                foreach (var (id, reason) in picks)
                {
                    Log.Write($"  Claude nimmt Moment bei {TimeSpan.FromSeconds(moments[id].Peak):h\\:mm\\:ss}: {reason}");
                }

                moments = picks.Take(max).Select(p => moments[p.Id]).OrderBy(m => m.Start).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Write($"Claude konnte nicht auswählen ({ex.Message}), es werden die stärksten Stellen genommen.");
                moments = MomentFinder.Pick(moments, info.DurationSeconds, max);
            }
            finally
            {
                try
                {
                    Directory.Delete(Path.Combine(folder, ".bilder"), true);
                }
                catch (IOException)
                {
                    // only stills
                }
            }
        }

        var done = 0;
        var failed = 0;
        for (var i = 0; i < moments.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var m = moments[i];
            var name = $"moment-{i + 1:00}_{TimeSpan.FromSeconds(m.Peak):h\\hmm\\mss\\s}.mp4";
            progress?.Report(new BatchProgress(chunks + i, chunks + moments.Count, name));
            try
            {
                var part = Path.Combine(folder, name);
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                await ProcessRunner.RunCheckedAsync(Ffmpeg.FfmpegPath,
                    ["-v", "error", "-y", "-ss", m.Start.ToString("0.###", ci), "-t", (m.End - m.Start).ToString("0.###", ci), "-i", video,
                     "-map", "0:v:0", "-map", "0:a?", "-c", "copy", "-avoid_negative_ts", "make_zero", part], ct: ct).ConfigureAwait(false);
                Log.Write($"Moment {i + 1}: {TimeSpan.FromSeconds(m.Start):h\\:mm\\:ss} bis {TimeSpan.FromSeconds(m.End):h\\:mm\\:ss} ({m.Why})");
                var finished = await Pipeline.ProcessAsync(part, game, null, Instant(Settings.Whisper.InstantImport), ct).ConfigureAwait(false);
                ClipFinished?.Invoke(finished);
                done++;
            }
            catch (Exception ex) when (IsClipError(ex, ct))
            {
                failed++;
                Log.Write($"Moment {i + 1} ging nicht: {ex.Message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }

        if (moments.Count == 0)
        {
            Log.Write("Keine passenden Momente gefunden (kein Lachen und nichts, was deutlich lauter ist als der Rest).");
        }

        return Finish(done, failed, moments.Count, ct, progress);
    }

    /// <summary>
    /// "Zeitraffer-Highlight": one short video from a whole gameplay video. The best scenes where someone talks run
    /// at normal speed with subtitles, the game in between runs as a short time-lapse, the rest is left out.
    /// </summary>
    public async Task<BatchResult> HighlightFromVideoAsync(string video, double targetSeconds, string? wish, string? gameOverride, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var info = await Ffmpeg.ProbeAsync(video, ct).ConfigureAwait(false);
        if (!info.HasAudio)
        {
            throw new InvalidDataException("Das Video hat keinen Ton. Für das Zeitraffer-Highlight sucht UClip die Stellen, wo geredet wird.");
        }

        var name = Path.GetFileName(video);
        Log.Write($"Zeitraffer-Highlight: {name} ({TimeSpan.FromSeconds(info.DurationSeconds):h\\:mm\\:ss}), Ziel etwa {targetSeconds:0} Sekunden");
        const double chunk = 600;
        var chunks = Math.Max(1, (int)Math.Ceiling(info.DurationSeconds / chunk));
        var steps = (chunks * 2) + 3;
        var words = new List<UCut.Transcription.Word>();
        var moments = new List<Moment>();
        var work = Directory.CreateTempSubdirectory("uclip-hl-");
        try
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            for (var i = 0; i < chunks; i++)
            {
                ct.ThrowIfCancellationRequested();
                var from = i * chunk;
                var len = Math.Min(chunk, info.DurationSeconds - from);
                progress?.Report(new BatchProgress(i * 2, steps, $"{name}: Ton durchsuchen {from / 60:0}-{(from + len) / 60:0} min"));
                var pcm = await Ffmpeg.ReadPcmAsync(video, from, len, 8000, info.AudioTracks.Count, ct).ConfigureAwait(false);
                moments.AddRange(MomentFinder.Scan(pcm, 8000, from));

                progress?.Report(new BatchProgress((i * 2) + 1, steps, $"{name}: Transkript {from / 60:0}-{(from + len) / 60:0} min"));
                var wav = Path.Combine(work.FullName, "audio.wav");
                await ProcessRunner.RunCheckedAsync(Ffmpeg.FfmpegPath,
                    ["-v", "error", "-y", "-ss", from.ToString("0.###", ci), "-t", len.ToString("0.###", ci), "-i", video,
                     .. UCut.Media.Ffmpeg.MixAudio(info.AudioTracks.Count), "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav], ct: ct).ConfigureAwait(false);
                var part = await _transcriber.TranscribeAsync(wav, ct).ConfigureAwait(false);
                words.AddRange(part.Shift(from).Words.Where(w => w.Start >= from - 0.01));
            }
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

        var scenes = UCut.Highlights.HighlightPlanner.Scenes(words, moments, info.DurationSeconds);
        Log.Write($"  {words.Count} Wörter, {scenes.Count} Szenen mit Reden oder Lachen/Schreien gefunden.");
        if (scenes.Count == 0)
        {
            Log.Write("  Keine Szenen gefunden (kein Reden, kein Lachen). Kein Highlight-Video.");
            return Finish(0, 0, 1, ct, progress);
        }

        var game = await ClipImport.ChooseGameAsync(video, gameOverride, Settings.Games, Games, DateTime.Now, GameAround).ConfigureAwait(false);
        List<int>? preferred = null;
        if (ClaudeClipWriter.IsAvailable && Settings.Writer.UseClaude)
        {
            progress?.Report(new BatchProgress(chunks * 2, steps, $"{name}: Claude wählt die besten Szenen"));
            try
            {
                preferred = await new UCut.Highlights.ClaudeSceneRanker(Settings.Writer.Model).RankAsync(scenes, game.FolderName, targetSeconds, wish, ct).ConfigureAwait(false);
                Log.Write($"  Claude findet diese Szenen am besten: {string.Join(", ", preferred)}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Write($"  Claude konnte nicht auswählen ({ex.Message}), es zählen Reden, Lachen und laute Stellen.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(wish))
        {
            Log.Write("  Wunsch wird ignoriert: dafür braucht UClip den Claude-Schlüssel (Einstellungen).");
        }

        var plan = UCut.Highlights.HighlightPlanner.Plan(scenes, words, info.DurationSeconds, targetSeconds, preferred);
        foreach (var s in plan.Scenes)
        {
            Log.Write($"  Szene {TimeSpan.FromSeconds(s.Start):h\\:mm\\:ss} ({s.Seconds:0} s, {s.Why}): {(s.Text.Length > 80 ? s.Text[..80] + " …" : s.Text)}");
        }

        Log.Write($"  Highlight-Video: {plan.Scenes.Count} Szenen, {plan.Parts.Count(p => p.Fast)} Zeitraffer, etwa {plan.Seconds:0} Sekunden");
        var folder = Path.Combine(Settings.OutputFolder, "_Highlights");
        Directory.CreateDirectory(folder);
        var condensed = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(video)} (Highlight).mkv");
        await UCut.Highlights.HighlightRenderer.BuildAsync(Ffmpeg.FfmpegPath, video, info, plan, condensed,
            (i, n) => progress?.Report(new BatchProgress((chunks * 2) + 1, steps, $"{name}: Teil {i + 1} von {n} zusammenbauen")), ct).ConfigureAwait(false);

        progress?.Report(new BatchProgress((chunks * 2) + 2, steps, $"{name}: Hochformat, Untertitel und Texte"));
        var outInfo = await Ffmpeg.ProbeAsync(condensed, ct).ConfigureAwait(false);
        try
        {
            var finished = await Pipeline.ProcessAsync(condensed, game, null, new ProcessOptions
            {
                Words = plan.Words,
                Cut = new UCut.Editing.CutPlan(0, outInfo.DurationSeconds, "Zeitraffer-Highlight: alles behalten"),
            }, ct).ConfigureAwait(false);
            ClipFinished?.Invoke(finished);
            return Finish(1, 0, 1, ct, progress);
        }
        catch (Exception ex) when (IsClipError(ex, ct))
        {
            Log.Write($"Highlight-Video ging nicht: {ex.Message}");
            return Finish(0, 1, 1, ct, progress);
        }
    }

    /// <summary>Plans the story of a reel; null = Claude (with the key). Tests put a fixed plan here.</summary>
    public UCut.Reels.StoryReelBuilder.PlanFunc? StoryPlanner { get; set; }

    /// <summary>Main story reel folder (Rohvideo, Fertig, Storyboards, _Werkzeug), e.g. G:\Clips.</summary>
    public string StoryFolder => string.IsNullOrWhiteSpace(Settings.StoryReel.Folder) ? Settings.OutputFolder : Settings.StoryReel.Folder;

    /// <summary>Folders outside the output folder that the gallery shows too (the story reels).</summary>
    public IReadOnlyList<string> ExtraClipFolders => [Path.Combine(StoryFolder, "Fertig")];

    public string StoryRawFolder => UCut.Reels.RawVideos.RawFolder(StoryFolder, Settings.StoryReel.RawFolder);

    /// <summary>Raw videos that wait for a story reel (oldest first).</summary>
    public IReadOnlyList<string> PendingRawVideos() =>
        UCut.Reels.RawVideos.Pending(StoryRawFolder, UCut.Reels.RawVideos.Load(UCut.Reels.RawVideos.ToolFolder(StoryFolder)), DateTime.Now);

    /// <summary>Ulei's Auto-Schnitt for every new video in the raw folder.</summary>
    public Task<BatchResult> ProcessRawFolderAsync(IProgress<BatchProgress>? progress = null, bool force = false, CancellationToken ct = default) =>
        StoryReelsAsync(null, progress, force, ct);

    /// <summary>
    /// Story reels from the given videos (null = the new ones in the raw folder). Each video gets up to two reels in "Fertig",
    /// a storyboard in "Storyboards" and a line in _Werkzeug\verarbeitet.json. The videos themselves are only read.
    /// </summary>
    /// <param name="force">Remove a lock that someone else left (only after Ulei confirmed that nothing else runs).</param>
    public async Task<BatchResult> StoryReelsAsync(IReadOnlyList<string>? videos, IProgress<BatchProgress>? progress = null, bool force = false, CancellationToken ct = default)
    {
        var tools = UCut.Reels.RawVideos.ToolFolder(StoryFolder);
        if (force)
        {
            UCut.Reels.RawVideos.Unlock(tools);
        }

        if (!UCut.Reels.RawVideos.TryLock(tools, DateTime.Now))
        {
            var why = UCut.Reels.RawVideos.LockText(tools, DateTime.Now);
            Log.Write($"Story-Reel: es läuft schon ein Durchgang. {why}");
            return new BatchResult(0, 0, false) { Blocked = why };
        }

        int done = 0, failed = 0, total = 0;
        try
        {
            var processed = UCut.Reels.RawVideos.Load(tools);
            var list = videos?.ToList() ?? UCut.Reels.RawVideos.Pending(StoryRawFolder, processed, DateTime.Now);
            total = list.Count;
            if (videos is null)
            {
                Log.Write(list.Count == 0 ? $"Story-Reel: keine neuen Rohvideos in {StoryRawFolder}." : $"Story-Reel: {list.Count} neue(s) Rohvideo(s) in {StoryRawFolder}.");
            }

            var (planner, plannerName) = StoryPlanner is not null ? (StoryPlanner, "Test")
                : !Settings.Writer.UseClaude ? (null, "")
                : ClaudeClipWriter.IsAvailable ? (new UCut.Reels.ClaudeStoryWriter(Settings.Writer.Model).PlanAsync, "Claude (Schlüssel)")
                : UCut.Reels.ClaudeCodeStoryWriter.Find() is { } cc ? (new UCut.Reels.ClaudeCodeStoryWriter(cc).PlanAsync, "Claude Code (dein Abo)")
                : ((UCut.Reels.StoryReelBuilder.PlanFunc?)null, "");
            if (list.Count > 0)
            {
                Log.Write(planner is null ? "Story-Reel: kein Claude gefunden, die Story wird ohne KI gesucht." : $"Story-Reel: die Story sucht {plannerName}.");
            }

            for (var i = 0; i < list.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var video = list[i];
                var name = Path.GetFileName(video);
                Log.Write($"Story-Reel: {name}");
                var game = await ClipImport.ChooseGameAsync(video, null, Settings.Games, Games, DateTime.Now, GameAround).ConfigureAwait(false);
                var builder = new UCut.Reels.StoryReelBuilder(Ffmpeg, _transcriber, Log.Write, StoryFolder) { Planner = planner, PlannerName = plannerName, Game = game.FolderName, Sounds = Settings.StoryReel.Sounds, CutSilenceOver = Settings.StoryReel.CutSilenceOver };
                var step = new Progress<string>(s => progress?.Report(new BatchProgress(i, list.Count, $"{name}: {s}")));
                UCut.Reels.RawResult result;
                try
                {
                    progress?.Report(new BatchProgress(i, list.Count, $"{name}: Format prüfen"));
                    result = await builder.BuildAsync(video, step, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsClipError(ex, ct))
                {
                    Log.Write($"  Story-Reel ging nicht: {ex.Message}");
                    result = new UCut.Reels.RawResult("fehler", [], ex.Message, null);
                }

                processed[name] = UCut.Reels.RawVideos.ToEntry(result, DateTime.Now, processed.GetValueOrDefault(name));
                UCut.Reels.RawVideos.Save(tools, processed);
                if (result.Status == "fehler")
                {
                    failed++;
                    continue;
                }

                done++;
                foreach (var reel in result.Reels)
                {
                    var metaPath = Path.ChangeExtension(reel.Video, ".json");
                    ClipFinished?.Invoke(new ClipResult(reel.Video, metaPath, UCut.Metadata.ClipMetadata.Load(metaPath)));
                }
            }
        }
        finally
        {
            UCut.Reels.RawVideos.Unlock(tools);
        }

        return Finish(done, failed, total, ct, progress);
    }

    /// <summary>
    /// Videos in the Aitum folder since <see cref="UCutSettings.WatchSince"/> that have no finished clip yet, oldest first.
    /// </summary>
    public IReadOnlyList<string> MissedAitumClips()
    {
        if (Settings.WatchSince is not { } since || !Directory.Exists(Settings.WatchFolder))
        {
            return [];
        }

        // Unloaded clips count as made: "Entladen" must not bring them back through the catch-up.
        var done = UCut.Library.ClipLibrary.Load(Settings.OutputFolder)
            .Concat(UCut.Library.ClipLibrary.LoadUnloaded(Settings.OutputFolder))
            .Select(c => c.Metadata.SourceFile)
            .Where(s => s.Length > 0)
            .Select(ClipImport.ClipKey) // a clip made from the MKV is not made again from its MP4
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(Settings.WatchFolder)
            .Where(ClipImport.IsVideo)
            .Select(Path.GetFullPath)
            .Where(f => !ClipImport.HasMp4Twin(f) && !done.Contains(ClipImport.ClipKey(f)) && File.GetLastWriteTimeUtc(f) >= since.UtcDateTime)
            .OrderBy(File.GetLastWriteTimeUtc)
            .ToList();
    }

    /// <summary>How long a fresh MKV waits for OBS to put the remuxed MP4 next to it.</summary>
    public TimeSpan RemuxWait { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How far apart two recordings may be to count as the same game session.</summary>
    internal static readonly TimeSpan SameSession = TimeSpan.FromHours(2);

    /// <summary>
    /// The game of the finished clip recorded closest to this time (within two hours), for clips caught up later
    /// when the game is no longer running. Null when there is none.
    /// </summary>
    public GameResult? GameAround(DateTime recorded)
    {
        try
        {
            var unknown = Settings.Games.UnknownFolder;
            var best = UCut.Library.ClipLibrary.Load(Settings.OutputFolder)
                .Where(c => c.Metadata.Game.Length > 0 && !c.Metadata.Game.Equals(unknown, StringComparison.OrdinalIgnoreCase)
                            && c.Metadata.Origin is null && File.Exists(c.Metadata.SourceFile))
                .Select(c => (Clip: c, Gap: (File.GetLastWriteTime(c.Metadata.SourceFile) - recorded).Duration()))
                .Where(x => x.Gap <= SameSession)
                .OrderBy(x => x.Gap)
                .FirstOrDefault();
            return best.Clip is null
                ? null
                : new GameResult(best.Clip.Metadata.Game, best.Clip.Metadata.Game, $"wie der Clip davor/danach ({best.Gap.TotalMinutes:0} min Abstand)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Watches the Aitum folder until cancelled. The game is detected the moment a clip appears.</summary>
    public async Task WatchAsync(CancellationToken ct)
    {
        if (!Directory.Exists(Settings.WatchFolder))
        {
            throw new InvalidDataException($"Der Aitum-Ordner existiert nicht: {Settings.WatchFolder}");
        }

        var detected = new ConcurrentDictionary<string, Task<GameResult>>(StringComparer.OrdinalIgnoreCase);
        using var watcher = new ClipWatcher(Settings.WatchFolder, Log.Write);
        watcher.FileAppeared += path => detected.TryAdd(path, Games.DetectAsync(ct));
        watcher.Start();
        var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Settings.RecycleRemuxedMkv)
            {
                foreach (var mkv in RemuxCleanup.Doubles(Settings.WatchFolder))
                {
                    await RemuxCleanup.RecycleIfSameAsync(mkv, Ffmpeg, Log.Write, ct).ConfigureAwait(false);
                }
            }

            // Clips Aitum saved while UCut was closed or "Auto" was off.
            var missed = MissedAitumClips();
            if (missed.Count > 0)
            {
                Log.Write($"{missed.Count} Aitum-Clip(s) von vorher werden nachgeholt.");
            }

            foreach (var file in missed)
            {
                ct.ThrowIfCancellationRequested();
                made.Add(ClipImport.ClipKey(file));
                try
                {
                    if (!await ClipWatcher.WaitUntilCompleteAsync(file, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    var game = await ClipImport.ChooseGameAsync(file, null, Settings.Games, Games, DateTime.Now, GameAround).ConfigureAwait(false);
                    var finished = await Pipeline.ProcessAsync(file, game, null, Instant(Settings.Whisper.InstantWatch), ct).ConfigureAwait(false);
                    ClipFinished?.Invoke(finished);
                }
                catch (Exception ex) when (IsClipError(ex, ct))
                {
                    Log.Write($"Fehler bei {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            Log.Write("Bereit. Neue Clips werden automatisch verarbeitet.");
            await foreach (var file in watcher.ReadFinishedAsync(ct).ConfigureAwait(false))
            {
                // OBS remux: the MKV comes first, the MP4 a moment later. Only the MP4 is made.
                if (await ClipImport.WaitForMp4TwinAsync(file, RemuxWait, ct).ConfigureAwait(false))
                {
                    detected.TryRemove(file, out _);
                    Log.Write($"{Path.GetFileName(file)} übersprungen, die MP4 daneben wird genommen.");
                    if (Settings.RecycleRemuxedMkv)
                    {
                        var mkv = file;
                        _ = Task.Run(() => RemuxCleanup.RecycleIfSameAsync(mkv, Ffmpeg, Log.Write, ct), CancellationToken.None);
                    }

                    continue;
                }

                if (!made.Add(ClipImport.ClipKey(file)))
                {
                    detected.TryRemove(file, out _);
                    continue;
                }

                try
                {
                    var game = detected.TryRemove(file, out var t) ? await t.ConfigureAwait(false) : await Games.DetectAsync(ct).ConfigureAwait(false);
                    // Not inside ?.Invoke(...): without a listener the clip would not be made at all.
                    var finished = await Pipeline.ProcessAsync(file, game, null, Instant(Settings.Whisper.InstantWatch), ct).ConfigureAwait(false);
                    ClipFinished?.Invoke(finished);
                }
                catch (Exception ex) when (IsClipError(ex, ct))
                {
                    Log.Write($"Fehler bei {Path.GetFileName(file)}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            Log.Write("Überwachung beendet.");
        }
    }

    /// <summary>All clips of the channel in the range, minus already loaded ones, funny-looking first.</summary>
    public async Task<TwitchSearchResult> SearchTwitchAsync(DateTimeOffset from, DateTimeOffset to, bool onlyFunny, int maxClips, CancellationToken ct = default)
    {
        if (!Twitch.IsConfigured)
        {
            throw new InvalidOperationException("Twitch ist noch nicht eingerichtet. Trag in den Einstellungen Kanal, Client-ID und Secret ein.");
        }

        Log.Write($"Suche Twitch-Clips von {Twitch.Channel} seit {from:dd.MM.yyyy} ...");
        var clips = await new TwitchClipSearch(Twitch, Log.Write).ListAsync(from, to, ct).ConfigureAwait(false);
        var archive = ClipArchive.Load(Settings.OutputFolder);
        var options = new TwitchClipSettings
        {
            OnlyFunny = onlyFunny,
            MaxClips = maxClips,
            MinViews = Settings.TwitchClips.MinViews,
            TopViewsShare = Settings.TwitchClips.TopViewsShare,
            FunnyWords = Settings.TwitchClips.FunnyWords,
        };
        var fresh = clips.Where(c => !archive.Contains(c.Id)).ToList();
        var candidates = FunnyFilter.Rank(fresh, options);
        Log.Write($"{candidates.Count} Clip(s) {(onlyFunny ? "sehen lustig aus" : "gefunden")}, {clips.Count - fresh.Count} schon früher geladen.");
        return new TwitchSearchResult(candidates, clips.Count, clips.Count - fresh.Count);
    }

    /// <summary>The original recording of a finished clip (Aitum file or Twitch download), or null when it is gone.</summary>
    public string? FindOriginal(UCut.Library.LibraryClip clip)
    {
        var meta = clip.Metadata;
        if (File.Exists(meta.SourceFile))
        {
            return meta.SourceFile;
        }

        if (meta.Origin is { Platform: "Twitch" } o && Directory.Exists(TwitchDownloadFolder))
        {
            var safeId = new string(o.Id.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
            return Directory.EnumerateFiles(TwitchDownloadFolder, "*_" + safeId + ".mp4").FirstOrDefault();
        }

        return null;
    }

    /// <summary>
    /// Makes a finished clip again from its original: with corrected words, another layout or a cam set by hand.
    /// Texts, uploads and the file name stay.
    /// </summary>
    public async Task<ClipResult> RedoAsync(UCut.Library.LibraryClip clip, ProcessOptions options, CancellationToken ct = default)
    {
        var meta = clip.Metadata;
        var source = FindOriginal(clip)
                     ?? throw new InvalidOperationException($"Das Original ist nicht mehr da ({meta.SourceFile}). Ohne Original kann der Clip nicht neu gemacht werden.");

        var origin = meta.Origin is { } og ? new ClipOrigin(og.RecordedAt, og.Platform, og.Id, og.Url, og.Title, og.Views) : null;
        var game = new GameResult(meta.Game, meta.Game, meta.GameSource);
        var cut = meta.Edit is { CutEnd: > 0 } e ? new UCut.Editing.CutPlan(e.CutStart, e.CutEnd, meta.CutNote) : null;
        Log.Write($"\"{clip.Title}\" wird neu gemacht ...");
        var result = await Pipeline.ProcessAsync(source, game, origin, options with
        {
            Cut = options.Cut ?? cut,
            Previous = meta,
            ReplacePath = clip.VideoPath,
        }, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// "Recreate": renders the clips again from their originals, exactly as they were (same cut, layout, cam and words).
    /// Clips from older versions without that info get a fresh transcript, so their words can be edited afterwards.
    /// Texts, funniness and uploads stay. One failed clip does not stop the others.
    /// </summary>
    public async Task<BatchResult> RecreateAsync(IReadOnlyList<UCut.Library.LibraryClip> clips, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        var failed = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                return new BatchResult(done, failed, true);
            }

            var clip = clips[i];
            progress?.Report(new BatchProgress(i, clips.Count, clip.Title));
            try
            {
                await RedoAsync(clip, SameAsBefore(clip.Metadata), ct).ConfigureAwait(false);
                done++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException)
            {
                failed++;
                Log.Write($"\"{clip.Title}\" übersprungen: {ex.Message}");
            }
        }

        Log.Write($"Recreate fertig: {done} neu gerendert, {failed} übersprungen.");
        return new BatchResult(done, failed, false);
    }

    /// <summary>
    /// "Hooks erneuern": Claude checks every clip's hook against what happens in it. Only clips whose hook changes are rendered again
    /// (same cut, words and texts). Older clips (title burnt in as hook) are always rendered again once checked.
    /// </summary>
    public async Task<BatchResult> RenewHooksAsync(IReadOnlyList<UCut.Library.LibraryClip> clips, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        var failed = 0;
        var same = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                return new BatchResult(done, failed, true);
            }

            var clip = clips[i];
            progress?.Report(new BatchProgress(i, clips.Count, clip.Title));
            try
            {
                var old = clip.Metadata.ScreenHook;
                var (hook, mood) = await Pipeline.SuggestHookAsync(clip, ct).ConfigureAwait(false);
                var moodChanged = !string.Equals(clip.Metadata.HookMood, mood, StringComparison.Ordinal) && hook is not null;
                if (clip.Metadata.ScreenHookSet && string.Equals(old ?? "", hook ?? "", StringComparison.Ordinal) && !moodChanged)
                {
                    same++;
                    Log.Write($"\"{clip.Title}\": Hook passt ({(old is null ? "keiner" : $"„{old}“")})");
                    continue;
                }

                if (FindOriginal(clip) is null)
                {
                    failed++;
                    Log.Write($"\"{clip.Title}\": neuer Hook wäre {(hook is null ? "keiner" : $"„{hook}“")}, aber das Original fehlt, Clip bleibt wie er ist");
                    continue;
                }

                Log.Write($"\"{clip.Title}\": Hook {(clip.Metadata.ScreenHookSet ? $"„{old ?? "keiner"}“" : "(alter Titel)")} → {(hook is null ? "keiner" : $"„{hook}“")}");
                clip.Metadata.ScreenHook = hook;
                clip.Metadata.ScreenHookSet = true;
                clip.Metadata.HookMood = mood;
                clip.Save();
                await RedoAsync(clip, SameAsBefore(clip.Metadata), ct).ConfigureAwait(false);
                done++;
            }
            catch (Exception ex) when (IsClipError(ex, ct) || ex is System.Net.Http.HttpRequestException)
            {
                failed++;
                Log.Write($"\"{clip.Title}\": Hook-Prüfung ging nicht: {ex.Message}");
                if (ex.Message.Contains("Claude-Schlüssel", StringComparison.Ordinal))
                {
                    throw;
                }
            }
        }

        Log.Write($"Hooks erneuert: {done} neu, {same} passten schon, {failed} gingen nicht.");
        return new BatchResult(done, failed, false);
    }

    private static ProcessOptions? Instant(bool instant) => instant ? null : new ProcessOptions { SkipTranscript = true };

    /// <summary>
    /// Subtitles for clips made with Instant Clip off: same cut, layout and texts, now with a transcript.
    /// One failed clip does not stop the others.
    /// </summary>
    public async Task<BatchResult> AddSubtitlesAsync(IReadOnlyList<UCut.Library.LibraryClip> clips, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        var failed = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                return Finish(done, failed, clips.Count, ct, progress);
            }

            var clip = clips[i];
            progress?.Report(new BatchProgress(i, clips.Count, clip.Title));
            try
            {
                await RedoAsync(clip, SameAsBefore(clip.Metadata) with { Words = null, NoCaptions = false }, ct).ConfigureAwait(false);
                done++;
            }
            catch (Exception ex) when (IsClipError(ex, ct))
            {
                failed++;
                Log.Write($"\"{clip.Title}\": Untertitel gingen nicht: {ex.Message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }

        return Finish(done, failed, clips.Count, ct, progress);
    }

    /// <summary>Makes the clips again without burnt-in subtitles (cut, layout, texts stay). "Untertitel nachholen" brings them back.</summary>
    public async Task<BatchResult> RemoveSubtitlesAsync(IReadOnlyList<UCut.Library.LibraryClip> clips, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        var failed = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var clip = clips[i];
            progress?.Report(new BatchProgress(i, clips.Count, clip.Title));
            try
            {
                await RedoAsync(clip, SameAsBefore(clip.Metadata) with { NoCaptions = true }, ct).ConfigureAwait(false);
                done++;
            }
            catch (Exception ex) when (IsClipError(ex, ct))
            {
                failed++;
                Log.Write($"\"{clip.Title}\": Untertitel entfernen ging nicht: {ex.Message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }

        return Finish(done, failed, clips.Count, ct, progress);
    }

    /// <summary>"Hook entfernen": the clips are rendered again without the text at the top. Cut, captions and texts stay.</summary>
    public async Task<BatchResult> RemoveHooksAsync(IReadOnlyList<UCut.Library.LibraryClip> clips, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        var failed = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var clip = clips[i];
            progress?.Report(new BatchProgress(i, clips.Count, clip.Title));
            try
            {
                if (FindOriginal(clip) is null)
                {
                    throw new InvalidOperationException("das Original fehlt");
                }

                clip.Metadata.ScreenHook = null;
                clip.Metadata.ScreenHookSet = true;
                clip.Save();
                await RedoAsync(clip, SameAsBefore(clip.Metadata), ct).ConfigureAwait(false);
                done++;
            }
            catch (Exception ex) when (IsClipError(ex, ct))
            {
                failed++;
                Log.Write($"\"{clip.Title}\": Hook entfernen ging nicht: {ex.Message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }

        return Finish(done, failed, clips.Count, ct, progress);
    }

    /// <summary>Options that rebuild a clip the way it was made last time.</summary>
    public static ProcessOptions SameAsBefore(UCut.Metadata.ClipMetadata meta)
    {
        var edit = meta.Edit;
        if (edit is null)
        {
            return new ProcessOptions();
        }

        UCut.Editing.ReframeMode? mode = Enum.TryParse<UCut.Editing.ReframeMode>(edit.Mode, out var m) ? m : null;
        return new ProcessOptions
        {
            Mode = mode,
            Cam = mode == UCut.Editing.ReframeMode.Split ? edit.Cam : null,
            Words = edit.Words.Count > 0 ? edit.Words.Select(w => new Word(w.Text, w.Start, w.End)).ToList() : null,
            NoCaptions = edit.NoCaptions,
            KeepOriginal = edit.KeepOriginal,
            Layout = Enum.TryParse<UCut.Editing.ClipLayout>(edit.Layout, out var l) ? l : null,
        };
    }

    /// <summary>Folder for the original Twitch downloads (kept, so a preview is not downloaded twice).</summary>
    public string TwitchDownloadFolder => string.IsNullOrWhiteSpace(Settings.TwitchClips.DownloadFolder)
        ? Path.Combine(Settings.OutputFolder, "_Twitch-Originale")
        : Settings.TwitchClips.DownloadFolder;

    /// <summary>Downloads one Twitch clip (or returns the file already there). Used for the preview and before processing.</summary>
    public Task<string> DownloadTwitchClipAsync(TwitchClip clip, CancellationToken ct = default) =>
        new ClipDownloader(Settings.TwitchClips.YtDlpPath).DownloadAsync(clip, TwitchDownloadFolder, ct);

    /// <summary>Downloads (yt-dlp) and processes the chosen Twitch clips. The overview CSV is updated after every clip.</summary>
    public async Task<BatchResult> ProcessTwitchAsync(IReadOnlyList<TwitchClip> clips, IProgress<BatchProgress>? progress = null, CancellationToken ct = default)
    {
        var archive = ClipArchive.Load(Settings.OutputFolder);
        var done = 0;
        var failed = 0;
        foreach (var clip in clips)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            progress?.Report(new BatchProgress(done + failed, clips.Count, clip.Title));
            try
            {
                Log.Write($"[{done + failed + 1}/{clips.Count}] \"{clip.Title}\" vom {clip.CreatedAt.ToLocalTime():dd.MM.yyyy} ({clip.ViewCount} Aufrufe) wird geladen ...");
                var file = await DownloadTwitchClipAsync(clip, ct).ConfigureAwait(false);
                var game = clip.GameName is { Length: > 0 } raw
                    ? new GameResult(GameDetector.ToFolderName(raw, Settings.Games), raw, "Twitch-Clip")
                    : new GameResult(Settings.Games.UnknownFolder, null, "Twitch-Clip");
                var origin = new ClipOrigin(clip.CreatedAt, "Twitch", clip.Id, clip.Url, clip.Title, clip.ViewCount);
                var result = await Pipeline.ProcessAsync(file, game, origin, Instant(Settings.Whisper.InstantImport), ct).ConfigureAwait(false);
                archive.Add(new ArchivedClip
                {
                    Id = clip.Id, Url = clip.Url, Title = clip.Title, Views = clip.ViewCount, CreatedAt = clip.CreatedAt,
                    Game = game.FolderName, Video = result.VideoPath, Score = result.Metadata.Score.Total,
                    Funniness = result.Metadata.Funniness?.Score, ProcessedAt = DateTimeOffset.Now,
                });
                archive.WriteOverview();
                ClipFinished?.Invoke(result);
                done++;
            }
            catch (Exception ex) when (IsClipError(ex, ct))
            {
                failed++;
                Log.Write($"Fehler bei {clip.Url}: {ex.Message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }

        if (archive.Clips.Count > 0)
        {
            Log.Write($"Übersicht (lustigste zuerst): {archive.WriteOverview()}");
        }

        return Finish(done, failed, clips.Count, ct, progress);
    }

    private BatchResult Finish(int done, int failed, int total, CancellationToken ct, IProgress<BatchProgress>? progress)
    {
        progress?.Report(new BatchProgress(done + failed, total, ""));
        var cancelled = ct.IsCancellationRequested;
        Log.Write(cancelled
            ? $"Abgebrochen: {done} fertig, {failed} mit Fehler."
            : failed == 0 ? $"Fertig: {done} Clip(s)." : $"Fertig: {done} Clip(s), {failed} mit Fehler.");
        return new BatchResult(done, failed, cancelled);
    }

    private static bool IsClipError(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested
        && ex is InvalidOperationException or IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or TaskCanceledException;

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
