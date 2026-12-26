using System.Text;

namespace UCut.Analysis;

/// <summary>
/// Titles, hook, hashtags and funniness through Claude Code (Ulei's subscription) instead of the paid API.
/// Same instructions as <see cref="ClaudeClipWriter"/>; Claude Code reads the stills itself.
/// </summary>
public sealed class ClaudeCodeClipWriter(string executable) : IClipWriter
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(4);

    internal const string JsonShape = """
        Antworte NUR mit einem JSON-Objekt (kein Text davor oder danach, kein ```), genau mit diesen Feldern:
        {"funniness":0,"funniness_reason":"","title":"","screen_hook":"","mood":"lustig","tiktok_caption":"","youtube_title":"","youtube_description":"","hashtags":["#..."]}
        mood ist genau eins von: lustig, horror, spannend, wut, krass, ruhig.
        """;

    public async Task<ClipText> WriteAsync(ClipContext context, CancellationToken ct = default)
    {
        var work = Directory.CreateTempSubdirectory("uclip-cc-text-");
        try
        {
            var prompt = new StringBuilder();
            prompt.AppendLine(ClaudeClipWriter.SystemPrompt);
            var frames = (context.Frames ?? []).Where(File.Exists).ToList();
            if (frames.Count > 0)
            {
                prompt.AppendLine("Standbilder aus dem Clip in zeitlicher Reihenfolge (lies sie mit dem Read-Werkzeug, sie liegen im aktuellen Ordner):");
                for (var i = 0; i < frames.Count; i++)
                {
                    var name = $"bild_{i + 1:00}{Path.GetExtension(frames[i])}";
                    File.Copy(frames[i], Path.Combine(work.FullName, name));
                    prompt.AppendLine("- " + name);
                }
            }

            prompt.AppendLine();
            prompt.AppendLine(ClaudeClipWriter.UserPrompt(context));
            prompt.AppendLine();
            prompt.AppendLine(JsonShape);
            var text = await ClaudeCode.AskAsync(executable, work.FullName, prompt.ToString(), Timeout, ct).ConfigureAwait(false);
            return ClaudeClipWriter.Parse(ClaudeCode.ExtractJson(text)) with { Source = "Claude Code" };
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
