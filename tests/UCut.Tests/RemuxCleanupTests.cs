using UCut.Media;
using UCut.Pipeline;

namespace UCut.Tests;

[Collection("RemuxCleanup")]
public class RemuxCleanupTests
{
    private static bool HasFfmpeg()
    {
        try
        {
            return ProcessRunner.RunAsync("ffmpeg", ["-version"]).Result.ExitCode == 0;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Die_MKV_kommt_nur_in_den_Papierkorb_wenn_die_MP4_gleich_ist()
    {
        if (!HasFfmpeg())
        {
            return;
        }

        var dir = Directory.CreateTempSubdirectory("remux-").FullName;
        var old = RemuxCleanup.Recycle;
        var recycled = new List<string>();
        RemuxCleanup.Recycle = recycled.Add;
        try
        {
            async Task Make(string name, double seconds, int tracks)
            {
                List<string> args = ["-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size=160x284:rate=30:duration={seconds}"];
                for (var k = 0; k < tracks; k++)
                {
                    args.AddRange(["-f", "lavfi", "-i", $"sine=f={300 + (k * 100)}:d={seconds}"]);
                }

                args.AddRange(["-map", "0:v"]);
                for (var k = 0; k < tracks; k++)
                {
                    args.AddRange(["-map", $"{k + 1}:a"]);
                }

                args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", Path.Combine(dir, name)]);
                await ProcessRunner.RunCheckedAsync("ffmpeg", args);
            }

            await Make("a.mkv", 2, 3);
            await Make("a.mp4", 2, 3);
            await Make("b.mkv", 2, 3);
            await Make("b.mp4", 2, 1); // different: stays
            await Make("c.mkv", 2, 3); // no MP4: stays
            Assert.Equal(["a.mkv", "b.mkv"], RemuxCleanup.Doubles(dir).Select(Path.GetFileName).Order());

            var ffmpeg = new Ffmpeg("ffmpeg", "ffprobe");
            foreach (var f in new[] { "a.mkv", "b.mkv", "c.mkv", "a.mp4" })
            {
                await RemuxCleanup.RecycleIfSameAsync(Path.Combine(dir, f), ffmpeg, _ => { }, CancellationToken.None);
            }

            Assert.Equal(["a.mkv"], recycled.Select(Path.GetFileName));
        }
        finally
        {
            RemuxCleanup.Recycle = old;
            Directory.Delete(dir, true);
        }
    }
}
