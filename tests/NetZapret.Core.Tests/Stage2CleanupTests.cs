using System.Diagnostics;
using NetZapret.Core;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>Регрессионные проверки общих утилит, вынесенных в Core при чистке дублей.</summary>
public sealed class Stage2CleanupTests
{
    [Theory]
    [InlineData(0, "сервер", "сервера", "серверов", "серверов")]
    [InlineData(1, "сервер", "сервера", "серверов", "сервер")]
    [InlineData(2, "сервер", "сервера", "серверов", "сервера")]
    [InlineData(4, "сервер", "сервера", "серверов", "сервера")]
    [InlineData(5, "сервер", "сервера", "серверов", "серверов")]
    [InlineData(11, "сервер", "сервера", "серверов", "серверов")]
    [InlineData(12, "сервер", "сервера", "серверов", "серверов")]
    [InlineData(14, "сервер", "сервера", "серверов", "серверов")]
    [InlineData(21, "сервер", "сервера", "серверов", "сервер")]
    [InlineData(22, "сервер", "сервера", "серверов", "сервера")]
    [InlineData(111, "сервер", "сервера", "серверов", "серверов")]
    [InlineData(-3, "сервер", "сервера", "серверов", "сервера")]
    public void Ru_Plural_HandlesRussianDeclensions(int count, string one, string few, string many, string expected)
    {
        Assert.Equal(expected, Ru.Plural(count, one, few, many));
        Assert.Equal($"{count} {expected}", Ru.Count(count, one, few, many));
    }

    [Fact]
    public void ProcessSnapshot_CapturesCurrentProcess()
    {
        using var current = Process.GetCurrentProcess();
        Assert.True(ProcessSnapshot.TryList(out var entries));
        Assert.Contains(entries, e => e.Id == current.Id && e.Name.Equals(current.ProcessName, StringComparison.OrdinalIgnoreCase));
        Assert.True(ProcessSnapshot.IsRunning(current.ProcessName));
        Assert.True(ProcessSnapshot.IsAnyRunning(["definitely-not-a-real-process-name", current.ProcessName]));
    }

    [Fact]
    public void AtomicFile_WriteAllBytes_And_ReadAllTextWithRetry_WorkCleanly()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-atomic-{Guid.NewGuid():N}");
        try
        {
            var binPath = Path.Combine(dir, "sub", "data.bin");
            byte[] payload = [0x01, 0x02, 0x03, 0xFE, 0xFF];
            AtomicFile.WriteAllBytes(binPath, payload);
            Assert.Equal(payload, File.ReadAllBytes(binPath));

            var textPath = Path.Combine(dir, "note.txt");
            AtomicFile.WriteAllText(textPath, "привет");
            Assert.Equal("привет", AtomicFile.ReadAllTextWithRetry(textPath));

            // Отсутствующий файл должен падать сразу без ожидания повторов.
            Assert.Throws<FileNotFoundException>(() =>
                AtomicFile.ReadAllTextWithRetry(Path.Combine(dir, "missing.txt"), attempts: 5, delayMs: 200));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SingBoxExecutable_DoesNotWalkUpIntoParentEnginesFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nz-sb-{Guid.NewGuid():N}");
        try
        {
            // Чужой sing-box в родительском engines/ НЕ должен подхватываться —
            // подъём вверх разрешён только для tools/.
            var foreign = Path.Combine(root, "engines", "sing-box", "sing-box.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
            File.WriteAllText(foreign, "stub");

            var child = Path.Combine(root, "app", "nested");
            Directory.CreateDirectory(child);

            Assert.Null(SingBoxExecutable.Find(child));

            // Штатный engines/sing-box рядом с программой находится сразу.
            var shipped = SingBoxExecutable.Shipped(child);
            Directory.CreateDirectory(Path.GetDirectoryName(shipped)!);
            File.WriteAllText(shipped, "stub");

            Assert.Equal(shipped, SingBoxExecutable.Find(child));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
