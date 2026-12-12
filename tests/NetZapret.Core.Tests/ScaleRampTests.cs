using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Шаг пересчёта окна (с --out-range=a и --payload=all) встаёт последним в каждую секцию TCP, когда пресет занижает множитель
/// окна (14.11): иначе имя, ушедшее в секцию без пересчёта, почти встаёт.
/// </summary>
public sealed class ScaleRampTests
{
    private static List<string> Line(string syn) =>
    [
        "--wf-tcp-out=80,443",
        "--lua-init=@lua/nz-video.lua",
        "--filter-tcp=*",
        "--hostlist-exclude=shield.txt",
        "--lua-desync=pass",
        "--new",
        "--name=googlevideo",
        "--filter-tcp=80,443",
        "--hostlist=lists/googlevideo.txt",
        "--out-range=-d8",
        "--lua-desync=nz_first2:reset:far=35",
        "--lua-desync=multidisorder:pos=1",
        "--new",
        "--name=QUIC",
        "--filter-udp=443",
        "--lua-desync=fake:blob=quic_google",
        "--new",
        "--name=Узлы видео",
        "--filter-tcp=443",
        "--ipset-ip=74.125.0.0/16",
        "--out-range=a",
        $"--lua-desync={syn}",
    ];

    [Fact]
    public void EveryTcpSectionButTheSynOneGetsTheRampLast()
    {
        var arguments = Line("nz_first2:syn:far=35:scale=1");

        ScaleRamp.Apply(arguments);

        var sections = string.Join(" ", arguments).Split(" --new ");

        // Голова со щитом, секция по имени — с пересчётом последним, под --out-range=a.
        Assert.EndsWith("--lua-desync=pass " + string.Join(" ", ScaleRamp.Tail), sections[0]);
        Assert.EndsWith("--lua-desync=multidisorder:pos=1 " + string.Join(" ", ScaleRamp.Tail), sections[1]);

        // UDP пересчёт не нужен, секция самого SYN пересчитывает окно сама.
        Assert.DoesNotContain(ScaleRamp.Step, sections[2]);
        Assert.DoesNotContain(ScaleRamp.Step, sections[3]);
    }

    [Fact]
    public void WithoutScaleNothingChanges()
    {
        var arguments = Line("nz_first2:syn:far=35");
        var before = arguments.ToList();

        ScaleRamp.Apply(arguments);

        Assert.Equal(before, arguments);
    }

    [Fact]
    public void ApplyingTwiceAddsNothing()
    {
        var arguments = Line("nz_first2:syn:scale=1");

        ScaleRamp.Apply(arguments);
        var once = arguments.ToList();
        ScaleRamp.Apply(arguments);

        Assert.Equal(once, arguments);
    }

    [Fact]
    public void DisjointAddressAndNon443TcpSectionsSkipRamp()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"nz-ramp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var listsDir = Path.Combine(tempDir, "lists");
            Directory.CreateDirectory(listsDir);
            File.WriteAllLines(Path.Combine(listsDir, "ipset-telegram.txt"), ["91.108.4.0/22", "149.154.160.0/20"]);
            File.WriteAllLines(Path.Combine(listsDir, "ipset-google-sub.txt"), ["173.194.128.0/17"]);

            var arguments = new List<string>
            {
                "--wf-tcp-out=80,443-65535",
                "--name=Telegram",
                "--filter-tcp=80,443,5222",
                "--ipset=lists/ipset-telegram.txt",
                "--lua-desync=send:repeats=2",
                "--new",
                "--name=HTTP only",
                "--filter-tcp=80,8080",
                "--hostlist-domains=example.com",
                "--lua-desync=pass",
                "--new",
                "--name=Google subset",
                "--filter-tcp=443",
                "--ipset=lists/ipset-google-sub.txt",
                "--lua-desync=fake:blob=tls_google",
                "--new",
                "--name=Узлы видео",
                "--filter-tcp=443",
                "--ipset-ip=74.125.0.0/16,173.194.0.0/16",
                "--out-range=a",
                "--payload=all",
                "--lua-desync=nz_first2:syn:far=35:scale=1",
            };

            // Сначала Apply без zapretRoot: не-443 уже пропущена, файловые ipset получили ramp с перестраховкой.
            ScaleRamp.Apply(arguments);
            var afterApply = string.Join(" ", arguments).Split(" --new ");
            Assert.Contains(ScaleRamp.Step, afterApply[0]);
            Assert.DoesNotContain(ScaleRamp.Step, afterApply[1]);
            Assert.Contains(ScaleRamp.Step, afterApply[2]);
            Assert.DoesNotContain(ScaleRamp.Step, afterApply[3]);

            // Затем StripRedundant с zapretRoot: Telegram (чужие сети) освобождается, Google subset остаётся.
            int stripped = ScaleRamp.StripRedundant(arguments, tempDir);
            Assert.Equal(1, stripped);

            var afterStrip = string.Join(" ", arguments).Split(" --new ");
            Assert.DoesNotContain(ScaleRamp.Step, afterStrip[0]);
            Assert.DoesNotContain(ScaleRamp.Step, afterStrip[1]);
            Assert.Contains(ScaleRamp.Step, afterStrip[2]);
            Assert.DoesNotContain(ScaleRamp.Step, afterStrip[3]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
