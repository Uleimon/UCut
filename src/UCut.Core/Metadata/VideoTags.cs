using UCut.Media;

namespace UCut.Metadata;

/// <summary>
/// Title, caption with hashtags and description inside the MP4 itself (title / comment / description tags),
/// so programs that read them (Windows "Eigenschaften", some upload pages) fill them in on their own.
/// </summary>
public static class VideoTags
{
    public static IReadOnlyList<(string Key, string Value)> From(ClipMetadata m)
    {
        var hashtags = string.Join(' ', m.YouTube.Tags.Where(t => t.Length > 0).Select(t => t.StartsWith('#') ? t : "#" + t));
        var caption = m.TikTok.Caption.Length > 0 ? m.TikTok.Caption : $"{m.YouTube.Title} {hashtags}".Trim();
        var tags = new List<(string, string)>
        {
            ("title", m.YouTube.Title),
            ("comment", caption),
            ("description", m.YouTube.Description),
            ("synopsis", m.YouTube.Description),
            ("keywords", hashtags),
            ("genre", m.Game),
        };
        return tags.Where(t => t.Item2.Length > 0).ToList();
    }

    public static List<string> Args(ClipMetadata m) =>
        From(m).SelectMany(t => new[] { "-metadata", $"{t.Key}={t.Value}" }).ToList();

    /// <summary>Writes the tags into the video without encoding again (a copy, takes a moment). Tracks and their names stay.</summary>
    public static async Task WriteAsync(string ffmpegPath, string video, ClipMetadata m, CancellationToken ct = default)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(video)!, "." + Path.GetFileNameWithoutExtension(video) + ".tags.mp4");
        try
        {
            await ProcessRunner.RunCheckedAsync(ffmpegPath,
                ["-v", "error", "-y", "-i", video, "-map", "0", "-c", "copy", .. Args(m), "-movflags", "+faststart", tmp], ct: ct).ConfigureAwait(false);
            FileRetry.Move(tmp, video);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }
}
