using System.Text;

namespace NetZapret.Core;

/// <summary>
/// Атомарная запись текстовых файлов: пишет во временный файл с уникальным именем
/// и подменяет целевой через <see cref="File.Move(string, string, bool)"/> с повторами.
/// </summary>
/// <remarks>
/// Обычная перезапись поверх целевого файла сначала обрезает его до нуля: соседний
/// процесс (окно, надзор, nz) в этот момент прочтёт пустоту или обрывок. Уникальное
/// имя <c>.tmp</c> защищает от затирания при параллельной записи из двух процессов.
/// </remarks>
public static class AtomicFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static void WriteAllText(string path, string content, Encoding? encoding = null)
    {
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(temp, content, encoding ?? Utf8NoBom);
            MoveWithRetry(temp, path);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public static void WriteAllLines(string path, IEnumerable<string> lines, Encoding? encoding = null)
    {
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllLines(temp, lines, encoding ?? Utf8NoBom);
            MoveWithRetry(temp, path);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static void MoveWithRetry(string temp, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(40);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }
}
