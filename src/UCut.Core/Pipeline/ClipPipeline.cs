using UCut.Analysis;
using UCut.Captions;
using UCut.Editing;
using UCut.Games;
using UCut.Media;
using UCut.Metadata;
using UCut.Settings;
using UCut.Transcription;

namespace UCut.Pipeline;

public sealed record ClipResult(string VideoPath, string MetadataPath, ClipMetadata Metadata);

/// <summary>Where a clip came from when it was not recorded just now (e.g. an old Twitch clip).</summary>
public sealed record ClipOrigin(DateTimeOffset RecordedAt, string Platform, string Id, string Url, string Title, int Views);

/// <summary>
/// Redo of a finished clip: keeps the cut, uses corrected words instead of a new transcript,
/// forces the layout or a cam position set by hand, and replaces the existing file.
/// </summary>
public sealed record ProcessOptions
{
    /// <summary>Split (cam on top), Crop (no cam, fills the screen) or Blur. Null = as in the settings.</summary>
    public ReframeMode? Mode { get; init; }

    /// <summary>Cam position set by hand (fractions of the source picture).</summary>
    public NormRect? Cam { get; init; }

    /// <summary>Corrected words in clip time (after the cut). Null = transcribe again.</summary>
    public IReadOnlyList<Word>? Words { get; init; }

    /// <summary>Keep this cut (source seconds) instead of planning again.</summary>
    public CutPlan? Cut { get; init; }

    /// <summary>Info file of the clip being redone: its texts, uploads and origin are kept.</summary>
    public ClipMetadata? Previous { get; init; }

    /// <summary>Existing clip file to replace (same name and folder).</summary>
    public string? ReplacePath { get; init; }

    /// <summary>No transcript now (Instant Clip off): faster, the clip is marked so the subtitles can follow later.</summary>
    public bool SkipTranscript { get; init; }

    /// <summary>Bildaufteilung for this clip. Null = as in the settings.</summary>
    public ClipLayout? Layout { get; init; }

    /// <summary>No word captions burnt in ("Untertitel entfernen"); the words stay in the info file for the title.</summary>
    public bool NoCaptions { get; init; }

    /// <summary>"Unverändert lassen": the video stays exactly as it is (no cut, no Hochformat, no captions, logo, music or hook);
    /// it only gets title, hashtags and the info file.</summary>
    public bool KeepOriginal { get; init; }
}

/// <summary>One clip from start to finish: transcript, cut, captions, logo, score, texts, info file.</summary>
public sealed class ClipPipeline(
    UCutSettings settings,
    Ffmpeg ffmpeg,
    ITranscriber transcriber,
    IClipWriter writer,
    Action<string> log,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Trending hashtags per game (null = off).</summary>
    public ITrendSource? Trends { get; init; }

    public Task<ClipResult> ProcessAsync(string sourceFile, GameResult game, ClipOrigin? origin = null, CancellationToken ct = default) =>
        ProcessAsync(sourceFile, game, origin, null, ct);

    public async Task<ClipResult> ProcessAsync(string sourceFile, GameResult game, ClipOrigin? origin, ProcessOptions? options, CancellationToken ct = default)
    {
        var work = Directory.CreateTempSubdirectory("ucut-");
        try
        {
            log($"Clip: {Path.GetFileName(sourceFile)} (Spiel: {game.FolderName}, erkannt über {game.Source})");
            var info = await ffmpeg.ProbeAsync(sourceFile, ct).ConfigureAwait(false);

            var transcript = new Transcript([]);
            var skipTranscript = options is { SkipTranscript: true, Words: null };
            if (options?.Words is not null)
            {
                log("  Korrigierte Untertitel werden verwendet");
            }
            else if (skipTranscript)
            {
                log("  Instant Clip ist aus: ohne Transkript geschnitten, Untertitel später in der Galerie nachholen");
            }
            else if (info.HasAudio)
            {
                var wav = Path.Combine(work.FullName, "audio.wav");
                await ffmpeg.ExtractWhisperAudioAsync(sourceFile, wav, info.AudioTracks.Count, ct).ConfigureAwait(false);
                log("  Transkript wird erstellt ...");
                transcript = await transcriber.TranscribeAsync(wav, ct).ConfigureAwait(false);
                log($"  Transkript: {(transcript.Words.Count == 0 ? "(keine Sprache)" : transcript.Text)}");
            }

            var keepOriginal = options is { KeepOriginal: true };
            var cut = keepOriginal
                ? new CutPlan(0, info.DurationSeconds, "Unverändert: das ganze Video bleibt, wie es ist")
                : options?.Cut is { } keep && keep.End <= info.DurationSeconds + 0.5
                ? keep
                : CutPlanner.Plan(info.DurationSeconds, transcript, settings.Cut);
            if (cut.Reason is not null)
            {
                log($"  Schnitt: {cut.Reason}");
            }

            var clipTranscript = options?.Words is { } edited
                ? new Transcript(edited.Where(w => w.Start < cut.Duration && w.Text.Trim().Length > 0).ToList())
                : transcript.Shift(-cut.Start);
            clipTranscript = new Transcript(clipTranscript.Words.Where(w => w.Start < cut.Duration).ToList());

            var reframeSettings = options?.Mode is { } forced ? WithMode(settings.Reframe, forced) : settings.Reframe;
            NormRect? cam = null;
            var camSource = "";
            if (!keepOriginal && Reframer.NeedsReframe(info.Width, info.Height, reframeSettings) && reframeSettings.Mode == ReframeMode.Split)
            {
                (cam, camSource) = await LocateCamAsync(sourceFile, info.Width, info.Height, cut, options?.Cam, ct).ConfigureAwait(false);
            }

            var reframe = keepOriginal ? null : Reframer.Plan(info.Width, info.Height, reframeSettings, cam);
            var (outWidth, outHeight) = reframe is null ? (info.Width, info.Height) : (reframe.TargetWidth, reframe.TargetHeight);
            if (reframe is not null)
            {
                log(reframe.Mode switch
                {
                    ReframeMode.Split => $"  Querformat ({info.Width}x{info.Height}): Cam {camSource}, kommt nach oben, Spiel darunter",
                    ReframeMode.Crop => $"  Querformat ({info.Width}x{info.Height}): wird auf 9:16 zugeschnitten",
                    _ => $"  Querformat ({info.Width}x{info.Height}): wird mit unscharfem Hintergrund ins Hochformat gesetzt",
                });
            }

            var logoPath = keepOriginal ? null : ResolveLogo();
            var layout = await CheckLayoutAsync(sourceFile, cut, reframe, logoPath, outWidth, outHeight, ct).ConfigureAwait(false);
            foreach (var note in layout.Notes)
            {
                log($"  Layout: {note}");
            }

            var withCaptions = !keepOriginal && settings.Captions.Enabled && clipTranscript.Words.Count > 0 && options is not { NoCaptions: true };
            var laughs = info.HasAudio ? await FindLaughsAsync(sourceFile, cut, clipTranscript, info.AudioTracks.Count, ct).ConfigureAwait(false) : LaughResult.None;

            // Text first: the title goes into the file name.
            var previous = options?.Previous;
            IReadOnlyList<string> trends = [];
            if (previous is null && Trends is not null)
            {
                trends = await Trends.GetAsync(game.FolderName, ct).ConfigureAwait(false);
                if (trends.Count > 0)
                {
                    log($"  Trend-Hashtags ({game.FolderName}): {string.Join(' ', trends)}");
                }
            }

            // Placeholder logic needs to know first whether a text gets written; pictures only then (and only for Claude).
            var placeholder = previous is not null && previous.Transcript.Trim().Length == 0
                              && TemplateClipWriter.IsPlaceholderTitle(previous.YouTube.Title, previous.Game)
                              && (clipTranscript.Words.Count > 0
                                  || previous.YouTube.Title.StartsWith($"{previous.Game} Clip", StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<string> frames = [];
            if ((previous is null || placeholder) && writer is ClaudeClipWriter)
            {
                frames = await ffmpeg.ExtractFramesAsync(sourceFile, cut.Start, cut.Duration, 4, work.FullName, ct: ct).ConfigureAwait(false);
            }

            var context = new ClipContext(
                clipTranscript.Text, game.FolderName, cut.Duration,
                settings.Games.Hashtags.TryGetValue(game.FolderName, out var gameTags) ? gameTags : [],
                settings.Games.CommonHashtags, settings.Writer.ChannelName, trends, laughs.Count,
                TemplateClipWriter.StableSeed(Path.GetFileName(sourceFile)), frames)
            {
                EarlierClips = previous is null || placeholder ? EarlierClipsOf(sourceFile, origin, game.FolderName) : [],
            };
            // Texts made without words ("GTA V Clip", a stock hook) get written anew once the words are there.
            // Old "GTA V Clip" titles also get a hook, even when nobody talks.
            if (placeholder)
            {
                log("  Titel war nur ein Platzhalter, jetzt gibt es Text: Titel und Hashtags werden neu geschrieben");
            }

            var text = previous is null || placeholder
                ? await WriteTextAsync(context, ct).ConfigureAwait(false)
                : FromPrevious(previous);
            if (text.Funniness is null && laughs.Count > 0)
            {
                // Without Claude: laughs are the best hint we have.
                text = text with { Funniness = Math.Min(10, 3 + 2 * laughs.Count), FunninessReason = $"{laughs.Count} Lacher erkannt (ohne Claude geschätzt)" };
            }

            var now = _time.GetLocalNow();
            // Old clips are named after the day they were recorded, so the game folder stays in order.
            var output = options?.ReplacePath is { Length: > 0 } replace
                ? Path.GetFullPath(replace)
                : OutputNaming.ClipPath(settings.OutputFolder, game.FolderName, origin?.RecordedAt.ToLocalTime() ?? now, text.Title);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var tmpOut = Path.Combine(work.FullName, "out.mp4");

            // No edge found in an upright clip: it is Ulei's Aitum layout (cam on top) as set in the logo settings.
            var camEdge = layout.CamEdge ?? (reframe is null && info.Height > info.Width ? settings.Logo.ExpectedCamEdge : null);

            // Bildaufteilung: only cam, only game or cam in the corner (needs the cam strip at the top).
            var clipLayout = keepOriginal ? ClipLayout.Standard : options?.Layout ?? settings.Cut.Layout;
            LayoutPlan? layoutPlan = null;
            if (clipLayout != ClipLayout.Standard)
            {
                if (camEdge is { } edge)
                {
                    var face = clipLayout == ClipLayout.CamOnly
                        ? await FindFaceAsync(sourceFile, cut, reframe, edge, [cut.Duration * 0.2, cut.Duration * 0.5, cut.Duration * 0.8], outWidth, outHeight, ct).ConfigureAwait(false)
                        : null;
                    // Ulei's layout (edge as expected): the game starts below name plate and logo; otherwise right under the cam.
                    var gameTop = Math.Abs(edge - settings.Logo.ExpectedCamEdge) < 0.03 ? settings.Logo.GameTop : edge + 0.02;
                    layoutPlan = new LayoutPlan(clipLayout, edge, face) { GameTop = gameTop };
                    log($"  Bildaufteilung: {ClipLayouts.NameOf(clipLayout)}");
                }
                else
                {
                    log($"  Bildaufteilung „{ClipLayouts.NameOf(clipLayout)}“ geht nur, wenn die Cam oben ist; dieser Clip bleibt wie aufgenommen");
                    clipLayout = ClipLayout.Standard;
                }
            }

            // Schnittstil: does the reaction zoom fit this clip (a clearly loud moment and a cam at the top)?
            ReactionPlan? reaction = null;
            if (!keepOriginal && settings.Cut.ReactionZoom && info.HasAudio && clipLayout != ClipLayout.CamOnly)
            {
                try
                {
                    var pcm = await ffmpeg.ReadPcmAsync(sourceFile, cut.Start, cut.Duration, 8000, info.AudioTracks.Count, ct).ConfigureAwait(false);
                    reaction = ReactionZoom.Plan(pcm, 8000, cut.Duration, camEdge);
                    if (reaction is not null)
                    {
                        var face = await FindFaceAsync(sourceFile, cut, reframe, reaction.CamEdge, [reaction.Peak - 1.0, reaction.Peak + 0.3, reaction.Peak + 1.5], outWidth, outHeight, ct).ConfigureAwait(false);
                        reaction = reaction with { Face = face };
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log($"  Reaktions-Zoom übersprungen: {ex.Message}");
                }

                log(reaction is null
                    ? "  Schnittstil: normal (kein Schrei oder Ausraster, der deutlich lauter ist als der Rest)"
                    : $"  Schnittstil: Reaktions-Zoom bei {reaction.Peak:0.0} s (Cam bildfüllend für {reaction.End - reaction.Start:0.0} s)");
            }

            // Text punch: the word shouted at the reaction moment, big in the middle.
            TextPunch? punch = null;
            if (reaction is not null && settings.Captions.TextPunch)
            {
                var shouted = clipTranscript.Words
                    .Where(w => w.Start >= reaction.Peak - 0.5 && w.Start <= reaction.Peak + 1.2)
                    .Select(w => new string(w.Text.Where(c => char.IsLetterOrDigit(c) || c == '\'').ToArray()))
                    .Where(w => w.Length > 0)
                    .Take(2)
                    .ToList();
                if (shouted.Count > 0)
                {
                    punch = new TextPunch(Math.Max(0, reaction.Peak - 0.1), Math.Min(cut.Duration, reaction.Peak + 1.4), string.Join(' ', shouted));
                    log($"  Text-Knaller: „{punch.Text}“ groß in der Mitte");
                }
            }

            // Word captions and the hook line (title at the top for the first seconds, like big streamers' shorts)
            string? assName = null;
            var hook = settings.Captions.HookEnabled && !keepOriginal ? CaptionBuilder.HookText(text.ScreenHook) : null;
            if (settings.Captions.HookEnabled && hook is null && !keepOriginal)
            {
                log(text.Source.StartsWith("Claude", StringComparison.Ordinal)
                    ? "  Hook-Text oben: keiner (nichts, was eine Überschrift braucht, oder ein laufendes Gespräch)"
                    : "  Hook-Text oben: keiner (ohne Claude-Schlüssel setzt UClip keine Hook ins Bild)");
            }
            if (withCaptions || hook is not null || punch is not null)
            {
                assName = "captions.ass";
                var ass = new CaptionBuilder(settings.Captions) { HookMood = text.Mood }.BuildAss(withCaptions ? clipTranscript : new Transcript([]), outWidth, outHeight, layoutPlan is null ? layout.CaptionY : null, hook, punch);
                await File.WriteAllTextAsync(Path.Combine(work.FullName, assName), UCut.Captions.TextFit.Clean(ass), ct).ConfigureAwait(false);
                if (hook is not null)
                {
                    log($"  Hook-Text oben: {hook.Replace("\\N", " ", StringComparison.Ordinal)} (Stimmung: {text.Mood ?? "?"}, Design: {CaptionStyles.HookFor(settings.Captions.HookStyle, text.Mood).Name})");
                }
            }

            // Background music: the song the clip had before, otherwise one from the music folder.
            string? music = null;
            if (settings.Audio.MusicEnabled && !keepOriginal)
            {
                music = previous?.Edit?.Music is { Length: > 0 } before && File.Exists(before)
                    ? before
                    : BackgroundMusic.Pick(settings.Audio.ResolvedMusicFolder, game.FolderName, TemplateClipWriter.StableSeed(Path.GetFileName(sourceFile)));
                log(music is null
                    ? $"  Musik: an, aber keine Lieder in {settings.Audio.ResolvedMusicFolder} (mp3, wav, m4a ...)"
                    : $"  Musik: {Path.GetFileName(music)} ({settings.Audio.MusicBelowDb:0} dB leiser als Stimme/Spiel)");
            }

            var audioPlan = new AudioPlan(music, settings.Audio.MusicBelowDb, settings.Audio.Ducking, settings.Audio.KeepSeparateTracks, info.AudioTracks);
            if (audioPlan.SeparateTracks && (info.AudioTracks.Count > 1 || (music is not null && info.HasAudio)))
            {
                log($"  Tonspuren: 1 = Mix (alles), dann {string.Join(", ", info.AudioTracks)}{(music is null ? "" : ", Musik")} einzeln (für Premiere)");
            }

            // Jump zoom at up to 3 laughs (not at the start where the hook is, not during the reaction zoom).
            var punchIns = settings.Cut.LaughZoom && !keepOriginal
                ? laughs.Moments
                    .Where(t => t >= settings.Captions.HookSeconds && t < cut.Duration - 0.5)
                    .Where(t => reaction is null || t < reaction.Start - 0.5 || t > reaction.End + 0.5)
                    .Take(3)
                    .Select(t => (Start: t, End: Math.Min(cut.Duration, t + 0.8)))
                    .ToList()
                : [];
            if (punchIns.Count > 0)
            {
                log($"  Zoom bei Lachern: {string.Join(", ", punchIns.Select(p => $"{p.Start:0.0} s"))}");
            }

            if (keepOriginal)
            {
                // Same picture, sound and quality: only copied into an MP4 (no new encoding).
                log("  Unverändert: Video wird nur kopiert (kein Schnitt, kein Hochformat, keine Untertitel, kein Logo, keine Musik)");
                await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath, KeepOriginalCommand(Path.GetFullPath(sourceFile), tmpOut), work.FullName, ct).ConfigureAwait(false);
            }
            else
            {
                var job = new RenderJob(Path.GetFullPath(sourceFile), tmpOut, cut, outWidth, outHeight, assName, logoPath, settings.Logo, layout.LogoCenterY, reframe, layout.UseCover, info.AudioTracks.Count, audioPlan, reaction, punchIns, layoutPlan);
                log("  Video wird gerendert ...");
                await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath, RenderCommand.Build(job), work.FullName, ct).ConfigureAwait(false);
            }

            // Intro/outro around the clip (second run, so cut, captions and zooms keep their clip times).
            var intro = keepOriginal ? null : await PartAsync(settings.Cut.IntroPath, "Intro", ct).ConfigureAwait(false);
            var outro = keepOriginal ? null : await PartAsync(settings.Cut.OutroPath, "Outro", ct).ConfigureAwait(false);
            if (intro is not null || outro is not null)
            {
                var rendered = await ffmpeg.ProbeAsync(tmpOut, ct).ConfigureAwait(false);
                var withParts = Path.Combine(work.FullName, "out-intro-outro.mp4");
                log($"  {(intro is null ? "" : $"Intro ({Path.GetFileName(intro.Path)}) ")}{(intro is not null && outro is not null ? "und " : "")}{(outro is null ? "" : $"Outro ({Path.GetFileName(outro.Path)}) ")}wird angehängt ...");
                await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath,
                    IntroOutro.Build(tmpOut, outWidth, outHeight, info.FrameRate, rendered.AudioTracks.Count, intro, outro, withParts), work.FullName, ct).ConfigureAwait(false);
                tmpOut = withParts;
            }

            FileRetry.Move(tmpOut, output);
            foreach (var stale in new[] { ".thumb.jpg", ".youtube.jpg" })
            {
                FileRetry.Delete(Path.ChangeExtension(output, stale));
            }

            var loudness = await ffmpeg.MeasureLoudnessAsync(output, ct).ConfigureAwait(false);
            if (settings.Writer.YouTubeThumbnail)
            {
                await MakeYouTubeThumbnailAsync(output, text.Title, laughs, loudness, cut.Duration, outWidth, outHeight, work.FullName, ct).ConfigureAwait(false);
            }
            var score = ClipScorer.Score(cut.Duration, clipTranscript, loudness, withCaptions);

            var meta = ClipMetadata.Create(output, Path.GetFullPath(sourceFile), game.FolderName, game.Source, cut.Duration, cut.Reason,
                                           clipTranscript.Text, score, text, now);
            if (origin is not null)
            {
                meta.Origin = new OriginInfo
                {
                    Platform = origin.Platform, Id = origin.Id, Url = origin.Url, Title = origin.Title, Views = origin.Views, RecordedAt = origin.RecordedAt,
                };
            }

            meta.SubtitlesPending = skipTranscript && info.HasAudio;
            meta.Laughs = [.. laughs.Moments];
            meta.Layout = new LayoutInfo { Status = layout.Status, CamEdge = layout.CamEdge, Notes = [.. layout.Notes] };
            meta.Edit = new EditInfo
            {
                CutStart = cut.Start, CutEnd = cut.End,
                Mode = reframe?.Mode.ToString() ?? "", Cam = reframe?.Cam,
                Words = clipTranscript.Words.Select(w => new WordInfo { Text = w.Text, Start = Math.Round(w.Start, 3), End = Math.Round(w.End, 3) }).ToList(),
                NoCaptions = options is { NoCaptions: true } || keepOriginal,
                KeepOriginal = keepOriginal,
                Music = music,
                ReactionAt = reaction?.Peak,
                Layout = options?.Layout?.ToString(),
            };
            if (previous is not null)
            {
                meta.CreatedAt = previous.CreatedAt;
                if (!placeholder)
                {
                    meta.Funniness = previous.Funniness;
                    meta.TextSource = previous.TextSource;
                }

                meta.Uploaded = previous.Uploaded;
                meta.Instagram = previous.Instagram;
                meta.Origin ??= previous.Origin;
                meta.SourceFile = previous.SourceFile.Length > 0 ? previous.SourceFile : meta.SourceFile;
            }
            var metaPath = Path.ChangeExtension(output, ".json");
            try
            {
                // Title and hashtags also inside the video file (Windows "Eigenschaften", upload pages that read them).
                await VideoTags.WriteAsync(ffmpeg.FfmpegPath, output, meta, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"  Titel/Hashtags konnten nicht ins Video geschrieben werden: {ex.Message}");
            }

            meta.Save(metaPath);

            var fun = text.Funniness is { } f ? $", Lustigkeit {f}/10" : "";
            log($"  Fertig: {output} (Score {score.Total}/100{fun})");
            return new ClipResult(output, metaPath, meta);
        }
        finally
        {
            try { work.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private async Task<LaughResult> FindLaughsAsync(string source, CutPlan cut, Transcript clipTranscript, int audioTracks, CancellationToken ct)
    {
        try
        {
            const int rate = 8000;
            var pcm = await ffmpeg.ReadPcmAsync(source, cut.Start, cut.Duration, rate, audioTracks, ct).ConfigureAwait(false);
            var laughs = LaughDetector.Detect(pcm, rate, clipTranscript);
            if (laughs.Count > 0)
            {
                log($"  Lacher: {laughs.Count} (bei {string.Join(", ", laughs.Moments.Select(m => m.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s"))})");
            }

            return laughs;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            log($"  Lacher-Erkennung übersprungen: {ex.Message}");
            return LaughResult.None;
        }
    }

    private async Task MakeYouTubeThumbnailAsync(string output, string title, LaughResult laughs, LoudnessProfile loudness, double duration, int width, int height, string work, CancellationToken ct)
    {
        try
        {
            var at = YouTubeThumbnail.PickMoment(laughs, loudness, duration);
            await File.WriteAllTextAsync(Path.Combine(work, "thumb.ass"), UCut.Captions.TextFit.Clean(YouTubeThumbnail.BuildAss(title, width, height, settings.Captions.Font)), ct).ConfigureAwait(false);
            await ProcessRunner.RunCheckedAsync(ffmpeg.FfmpegPath, YouTubeThumbnail.Command(output, at, "thumb.ass", Path.ChangeExtension(output, ".youtube.jpg")), work, ct).ConfigureAwait(false);
            log($"  YouTube-Vorschaubild bei {at:0.0} s");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            log($"  YouTube-Vorschaubild ging nicht: {ex.Message}");
        }
    }

    /// <summary>
    /// "Hooks erneuern": lets Claude look at the finished clip again (stills, words, clips just before it) and say which hook fits.
    /// Null = no hook fits. Throws when Claude is not set up or does not answer.
    /// </summary>
    public async Task<(string? Hook, string? Mood)> SuggestHookAsync(UCut.Library.LibraryClip clip, CancellationToken ct = default)
    {
        if (writer is not ClaudeClipWriter)
        {
            throw new InvalidOperationException("Hooks erneuern braucht den Claude-Schlüssel (Einstellungen → Claude).");
        }

        var m = clip.Metadata;
        var work = Directory.CreateTempSubdirectory("ucut-hook-");
        try
        {
            var frames = await ffmpeg.ExtractFramesAsync(clip.VideoPath, 0, Math.Max(1, m.DurationSeconds), 4, work.FullName, ct: ct).ConfigureAwait(false);
            var origin = m.Origin is { } o ? new ClipOrigin(o.RecordedAt, o.Platform, o.Id, o.Url, o.Title, o.Views) : null;
            var context = new ClipContext(m.Transcript, m.Game, m.DurationSeconds, [], [], settings.Writer.ChannelName, [], m.Laughs.Count, 0, frames)
            {
                EarlierClips = File.Exists(m.SourceFile) || origin is not null ? EarlierClipsOf(m.SourceFile, origin, m.Game) : [],
            };
            try
            {
                var text = await writer.WriteAsync(context, ct).ConfigureAwait(false);
                return (text.ScreenHook, text.Mood);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
            {
                throw new InvalidOperationException("Claude antwortet nicht: " + ex.Message, ex);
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
                // only stills
            }
        }
    }

    private async Task<ClipText> WriteTextAsync(ClipContext context, CancellationToken ct)
    {
        try
        {
            return await writer.WriteAsync(context, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && writer is not TemplateClipWriter)
        {
            log($"  Claude nicht erreichbar ({ex.Message}), nutze Vorlage für Titel und Hashtags");
            return await new TemplateClipWriter().WriteAsync(context, ct).ConfigureAwait(false);
        }
    }

    /// <summary>ffmpeg: every stream copied as it is into an MP4 (picture, all sound tracks, no new encoding).</summary>
    internal static List<string> KeepOriginalCommand(string source, string output) =>
        ["-v", "error", "-y", "-i", source, "-map", "0:v", "-map", "0:a?", "-c", "copy", "-map_metadata", "0", "-movflags", "+faststart", output];

    private string? ResolveLogo()
    {
        if (!settings.Logo.Enabled)
        {
            return null;
        }

        var path = string.IsNullOrWhiteSpace(settings.Logo.Path)
            ? Path.Combine(AppContext.BaseDirectory, "assets", "uleimon-logo.png")
            : settings.Logo.Path;
        if (!File.Exists(path))
        {
            log($"  Logo nicht gefunden: {path} (Clip wird ohne Logo gerendert)");
            return null;
        }

        return Path.GetFullPath(path);
    }

    /// <summary>Cam by hand, from the settings, found in the picture, or a known position from earlier clips (in that order).</summary>
    private async Task<(NormRect? Cam, string Source)> LocateCamAsync(string video, int width, int height, CutPlan cut, NormRect? manual, CancellationToken ct)
    {
        var memory = CamMemory.ForOutput(settings.OutputFolder);
        if (manual is not null)
        {
            memory.Remember(manual, width, height, weight: 5);
            return (manual, "von Hand gesetzt");
        }

        if (settings.Reframe.CamRect is { } fixedCam)
        {
            return (fixedCam, "aus den Einstellungen");
        }

        const int w = 320, h = 180, n = 8;
        var frames = new List<byte[]>();
        for (var i = 0; i < n; i++)
        {
            var (px, _, _) = await ffmpeg.GrabFrameAsync(video, cut.Start + cut.Duration * (i + 0.5) / n, w, h, "rgb24", ct: ct).ConfigureAwait(false);
            frames.Add(px);
        }

        if (CamFinder.Find(frames, w, h) is { } found)
        {
            memory.Remember(found, width, height);
            return (found, "gefunden");
        }

        var best = memory.Candidates(width, height)
            .Select(c => (Cam: c, Score: CamFinder.Verify(frames, w, h, c)))
            .Where(c => c.Score >= CamFinder.VerifyMinScore)
            .OrderByDescending(c => c.Score)
            .FirstOrDefault();
        return best.Cam is not null ? (best.Cam, "an einer bekannten Stelle aus früheren Clips gefunden") : (null, "");
    }

    private static ReframeSettings WithMode(ReframeSettings s, ReframeMode mode) => new()
    {
        Enabled = true, Mode = mode, FallbackMode = s.FallbackMode, CamRect = s.CamRect, MaxCamHeight = s.MaxCamHeight,
        FocusX = s.FocusX, TargetWidth = s.TargetWidth, TargetHeight = s.TargetHeight,
    };

    /// <summary>Clips of the same game recorded up to 20 minutes before this one (newest first, at most 3): same stream, maybe the same talk.</summary>
    private List<string> EarlierClipsOf(string sourceFile, ClipOrigin? origin, string game)
    {
        try
        {
            var at = origin?.RecordedAt ?? new DateTimeOffset(File.GetLastWriteTime(sourceFile));
            static DateTimeOffset When(ClipMetadata m) => m.Origin?.RecordedAt
                ?? (File.Exists(m.SourceFile) ? new DateTimeOffset(File.GetLastWriteTime(m.SourceFile)) : m.CreatedAt);
            return UCut.Library.ClipLibrary.Load(settings.OutputFolder)
                .Where(c => string.Equals(c.Metadata.Game, game, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(Path.GetFullPath(c.Metadata.SourceFile), Path.GetFullPath(sourceFile), StringComparison.OrdinalIgnoreCase))
                .Select(c => (Clip: c, Ago: at - When(c.Metadata)))
                .Where(x => x.Ago > TimeSpan.Zero && x.Ago <= TimeSpan.FromMinutes(20))
                .OrderBy(x => x.Ago)
                .Take(3)
                .Select(x =>
                {
                    var said = x.Clip.Metadata.Transcript.Trim();
                    said = said.Length > 200 ? said[..200] + " …" : said;
                    return $"vor {Math.Max(1, (int)Math.Round(x.Ago.TotalMinutes))} Min.: Hook „{x.Clip.Metadata.ScreenHook ?? ""}“, gesagt: {(said.Length == 0 ? "(nichts)" : said)}";
                })
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static ClipText FromPrevious(ClipMetadata m) => new(
        m.YouTube.Title, m.TikTok.Caption, m.YouTube.Title, m.YouTube.Description, m.YouTube.Tags.Select(t => "#" + t).ToList(),
        m.Funniness?.Score, m.Funniness?.Reason, m.TextSource) { ScreenHook = m.ScreenHook, Mood = m.HookMood };

    /// <summary>Intro/outro file from the settings, or null (not set, or missing: then a note in the log).</summary>
    private async Task<ClipPart?> PartAsync(string path, string what, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!File.Exists(path))
        {
            log($"  {what} nicht gefunden: {path} (Clip wird ohne gemacht)");
            return null;
        }

        if (IntroOutro.IsPicture(path))
        {
            return new ClipPart(path, true, false, IntroOutro.PictureSeconds);
        }

        var partInfo = await ffmpeg.ProbeAsync(path, ct).ConfigureAwait(false);
        return new ClipPart(path, false, partInfo.HasAudio, partInfo.DurationSeconds);
    }

    /// <summary>Face position in the cam strip (average of 3 pictures at these clip seconds), so a zoom on the cam is centred on it.</summary>
    private async Task<(double X, double Y)?> FindFaceAsync(string video, CutPlan cut, ReframePlan? reframe, double camEdge, double[] clipSeconds, int outWidth, int outHeight, CancellationToken ct)
    {
        if (reframe is not null)
        {
            return null; // the reframed picture only exists after the render; keep the strip centred
        }

        var found = new List<(double X, double Y)>();
        foreach (var t in clipSeconds)
        {
            try
            {
                var at = cut.Start + Math.Clamp(t, 0, cut.Duration - 0.1);
                const int w = 160;
                var h = Math.Max(8, (int)Math.Round(w * (double)outHeight / outWidth * camEdge));
                var (px, _, _) = await ffmpeg.GrabFrameAsync(video, at, w, h, "rgb24", $"crop=iw:trunc(ih*{camEdge.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}):0:0", ct).ConfigureAwait(false);
                if (ReactionZoom.FindFace(px, w, h) is { } f)
                {
                    found.Add(f);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                // one picture less
            }
        }

        if (found.Count == 0)
        {
            log("  Cam-Zoom: kein Gesicht gefunden, Cam wird mittig gezeigt");
            return null;
        }

        var face = (found.Average(f => f.X), found.Average(f => f.Y));
        log($"  Cam-Zoom: Gesicht bei {face.Item1:P0} / {face.Item2:P0} der Cam, Zoom wird darauf ausgerichtet");
        return face;
    }

    private async Task<LayoutDecision> CheckLayoutAsync(string video, CutPlan cut, ReframePlan? reframe, string? logoPath,
                                                         int outWidth, int outHeight, CancellationToken ct)
    {
        var logoHeight = 0.05;
        if (logoPath is not null)
        {
            var (lw, lh) = LogoPlacement.ReadPngSize(logoPath);
            logoHeight = settings.Logo.WidthFraction * outWidth * lh / lw / outHeight;
        }

        var edges = new List<double?>();
        if (reframe is null)
        {
            // Look at three moments of the clip; the cam frame stays put while the game picture moves.
            foreach (var f in new[] { 0.25, 0.5, 0.75 })
            {
                var (px, w, h) = await ffmpeg.GrabGrayFrameAsync(video, cut.Start + cut.Duration * f, 90, 160, ct).ConfigureAwait(false);
                edges.Add(CamEdgeDetector.FindEdge(px, w, h));
            }
        }

        return LayoutChecker.Decide(edges, reframe, settings.Logo, settings.Captions, logoHeight);
    }
}
