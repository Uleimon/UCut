using System.Globalization;
using System.Text;

namespace UCut.Reels;

/// <summary>
/// Plans the story through Claude Code on Ulei's PC (the "claude" command, signed in with the Claude subscription),
/// so no paid API key is needed. Claude Code reads the contact sheets itself (Read tool only) and answers with the plan as JSON.
/// </summary>
public sealed class ClaudeCodeStoryWriter(string executable)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    /// <summary>The claude command, or null when Claude Code is not installed.</summary>
    public static string? Find() => UCut.Analysis.ClaudeCode.Find();

    internal const string JsonShape = """
        Antworte NUR mit einem JSON-Objekt (kein Text davor oder danach, kein ```), genau in dieser Form:
        {"skip_reason":"","reels":[{"title":"","story":"","hook":[{"text":"","color":"white"},{"text":"","color":"green"}],"emoji":"😭",
          "ranges":[{"start":0,"end":0}],"big":[{"start":0,"end":0,"shake":false}],"slow_zoom":[{"start":0,"end":0}],
          "pointe":[{"time":0,"text":""}],"sfx":[{"kind":"boom","time":0}],"replace_gameplay":{"use":false,"before":0,"broll_start":0},
          "caption_skip":[{"start":0,"end":0}],"caption_fix":[{"from":"","to":""}],"hashtags":[""],"unused":[""]}]}
        color ist "white" oder "green", emoji eins von 😭 🫣 🤡 🔥 💀, sfx.kind eins von womp, riser_to, boom. Leere Listen sind erlaubt.
        """;

    public static string ExtractJson(string text) => UCut.Analysis.ClaudeCode.ExtractJson(text);

    public static string ResultText(string stdout) => UCut.Analysis.ClaudeCode.ResultText(stdout);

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

            var text = await UCut.Analysis.ClaudeCode.AskAsync(executable, work.FullName, prompt.ToString(), Timeout, ct).ConfigureAwait(false);
            return StoryPlanJson.Parse(ExtractJson(text), duration);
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

}
