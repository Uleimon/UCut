namespace UCut.Editing;

/// <summary>Picks the background music for a clip from the music folder.</summary>
public static class BackgroundMusic
{
    private static readonly string[] Extensions = [".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac"];

    /// <summary>
    /// A subfolder named like the game (e.g. "Musik\GTA V") wins, otherwise the songs directly in the folder.
    /// The same clip always gets the same song (seed), different clips get different ones. Null = no music there.
    /// </summary>
    public static string? Pick(string folder, string game, int seed)
    {
        foreach (var dir in new[] { Path.Combine(folder, game), folder })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            var songs = Directory.EnumerateFiles(dir).Where(IsMusic).Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (songs.Count > 0)
            {
                return songs[(int)((uint)seed % (uint)songs.Count)];
            }
        }

        return null;
    }

    public static bool IsMusic(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
