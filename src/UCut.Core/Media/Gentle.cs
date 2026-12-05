using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UCut.Media;

/// <summary>
/// Keeps the PC usable while UCut works: helper programs (ffmpeg, yt-dlp, Whisper) run at lower priority
/// and the video encoder uses only half the cores. Ulei's mouse lagged badly while clips were being made.
/// </summary>
public static partial class Gentle
{
    /// <summary>Full power while nobody uses the PC (set from the settings).</summary>
    public static bool FullPowerWhenIdle { get; set; } = true;

    public static TimeSpan IdleAfter { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>For tests and the worker process: overrides the idle check.</summary>
    internal static Func<bool>? AwayOverride { get; set; }

    /// <summary>True = someone uses the PC (or full power is switched off): be gentle.</summary>
    public static bool HoldBack => !(FullPowerWhenIdle && UserIsAway());

    /// <summary>Threads for x264: half the logical cores while someone uses the PC, all of them when nobody does.</summary>
    public static string EncoderThreads =>
        (HoldBack ? Math.Max(2, Environment.ProcessorCount / 2) : Environment.ProcessorCount).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Process> Running = new();
    private static Timer? _watch;
    private static bool? _lastHoldBack;

    /// <summary>
    /// A started helper program runs "below normal" while someone uses the PC, so mouse, games and OBS come first,
    /// and at normal priority while nobody does. It is switched back and forth while it runs.
    /// </summary>
    public static void Lower(Process process)
    {
        Apply(process, HoldBack);
        try
        {
            Running[process.Id] = process;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        _watch ??= new Timer(_ => Recheck(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    /// <summary>Raised when UClip switches between gentle and full power (true = gentle).</summary>
    public static event Action<bool>? ModeChanged;

    private static void Recheck()
    {
        var hold = HoldBack;
        foreach (var (id, p) in Running)
        {
            bool exited;
            try
            {
                exited = p.HasExited;
            }
            catch (InvalidOperationException)
            {
                exited = true;
            }

            if (exited)
            {
                Running.TryRemove(id, out _);
            }
            else if (hold != _lastHoldBack)
            {
                Apply(p, hold);
            }
        }

        if (hold != _lastHoldBack && _lastHoldBack is not null && !Running.IsEmpty)
        {
            ModeChanged?.Invoke(hold);
        }

        _lastHoldBack = hold;
    }

    private static void Apply(Process process, bool holdBack)
    {
        try
        {
            process.PriorityClass = holdBack ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            // Already finished or not allowed: it then just keeps its priority.
        }
    }

    /// <summary>No mouse or keyboard input for <see cref="IdleAfter"/> and no fullscreen game or presentation running.</summary>
    public static bool UserIsAway()
    {
        if (AwayOverride is { } o)
        {
            return o();
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info))
            {
                return false;
            }

            var idleMs = unchecked((uint)Environment.TickCount - info.Time);
            if (idleMs < IdleAfter.TotalMilliseconds)
            {
                return false;
            }

            // 2 = busy (fullscreen app), 3 = Direct3D fullscreen game, 4 = presentation mode: a controller game counts as "in use".
            return SHQueryUserNotificationState(out var state) != 0 || state is not (2 or 3 or 4);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo info);

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    /// <summary>Windows background mode for this process (low CPU, disk and memory priority). Used by the Whisper worker.</summary>
    public static void BackgroundModeForThisProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = SetPriorityClass(GetCurrentProcess(), ProcessModeBackgroundBegin);
        }
        else
        {
            Lower(Process.GetCurrentProcess());
        }
    }

    private const uint ProcessModeBackgroundBegin = 0x00100000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(IntPtr process, uint priorityClass);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();
}
