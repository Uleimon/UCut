using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using UCut.Media;

namespace UCut.Reels;

/// <summary>
/// Plans the story through Claude Code on Ulei's PC (the "claude" command, signed in with the Claude subscription),
/// so no paid API key is needed. Claude Code reads the contact sheets itself (Read tool only) and answers with the plan as JSON.
/// </summary>
public sealed class ClaudeCodeStoryWriter(string executable)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    /// <summary>The claude command, or null when Claude Code is not installed.</summary>
    public static string? Find()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : ["claude"];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        dirs.Add(Path.Combine(home, ".local", "bin"));
        dirs.Add(Path.Combine(home, ".claude", "local"));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (var dir in dirs)
        {
            foreach (var name in names)
            {
                try
                {
                    var path = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }
                catch (ArgumentException)
                {
                    // odd PATH entry
                }
            }
        }

        return null;
    }

    internal const string JsonShape = """
        Antworte NUR mit einem JSON-Objekt (kein Text davor oder danach, kein ```), genau in dieser Form:
        {"skip_reason":"","reels":[{"title":"","story":"","hook":[{"text":"","color":"white"},{"text":"","color":"green"}],"emoji":"😭",
          "ranges":[{"start":0,"end":0}],"big":[{"start":0,"end":0,"shake":false}],"slow_zoom":[{"start":0,"end":0}],
          "pointe":[{"time":0,"text":""}],"sfx":[{"kind":"boom","time":0}],"replace_gameplay":{"use":false,"before":0,"broll_start":0},
          "caption_skip":[{"start":0,"end":0}],"caption_fix":[{"from":"","to":""}],"hashtags":[""],"unused":[""]}]}
        color ist "white" oder "green", emoji eins von 😭 🫣 🤡 🔥 💀, sfx.kind eins von womp, riser_to, boom. Leere Listen sind erlaubt.
        """;

    /// <summary>The JSON object in Claude Code's answer (it sometimes wraps it in ``` or adds a sentence).</summary>
    public static string ExtractJson(string text)
    {
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            throw new InvalidDataException("Claude Code hat keinen Plan geschickt.");
        }

        return text[start..(end + 1)];
    }

    /// <summary>The "result" text of `claude -p --output-format json`; throws when Claude Code reports an error (e.g. limit reached).</summary>
    public static string ResultText(string stdout)
    {
        using var doc = JsonDocument.Parse(stdout.Trim());
        var root = doc.RootElement;
        var result = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
        if (root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True)
        {
            throw new InvalidOperationException("Claude Code: " + (result.Length > 0 ? result : "Fehler"));
        }

        return result;
    }

    public async Task<StoryAnswer> PlanAsync(string videoName, double duration, IReadOnlyList<ReelWord> words, IReadOnlyList<ContactSheet> sheets, CancellationToken ct = default)
    {
        var ci = CultureInfo.InvariantCulture;
        var work = Directory.CreateTempSubdirectory("uclip-cc-");
        try
        {
            var prompt = new StringBuilder();
            prompt.AppendLine(ClaudeStoryWriter.Rules);
            prompt.AppendLine(ci, $"Video: {videoName}, Länge {duration:0.0} s.");
            prompt.AppendLine("Transkript mit Wortzeiten (Sekunden):");
            prompt.AppendLine(words.Count == 0 ? "(kein Text erkannt)" : ClaudeStoryWriter.TranscriptLines(words));
            prompt.AppendLine("Kontaktbögen (lies sie mit dem Read-Werkzeug, sie liegen im aktuellen Ordner):");
            var n = 0;
            foreach (var s in sheets.Where(s => File.Exists(s.File)))
            {
                var name = $"bogen_{++n:00}.jpg";
                File.Copy(s.File, Path.Combine(work.FullName, name));
                prompt.AppendLine(ci, $"- {name}: {s.What}, {s.Columns} Bilder pro Reihe, von links nach rechts und oben nach unten; Bild k zeigt Sekunde {s.First:0.#} + k*{s.Every:0.#}.");
            }

            prompt.AppendLine();
            prompt.AppendLine(JsonShape);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var (code, stdout, stderr) = await RunAsync(work.FullName, prompt.ToString(), timeout.Token).ConfigureAwait(false);
            if (code != 0 && stdout.Trim().Length == 0)
            {
                var tail = stderr.Trim();
                throw new InvalidOperationException($"Claude Code ist mit Code {code} beendet: {(tail.Length > 300 ? tail[..300] : tail)}");
            }

            return StoryPlanJson.Parse(ExtractJson(ResultText(stdout)), duration);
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

    private async Task<(int Code, string StdOut, string StdErr)> RunAsync(string cwd, string prompt, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-p", "--output-format", "json", "--max-turns", "20", "--allowedTools", "Read" })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            Gentle.Lower(process);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("Claude Code konnte nicht gestartet werden.", ex);
        }

        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }
}
