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

    public static void WriteAllText(string path, string content, Encoding? encoding = null) =>
        WriteThroughTemp(path, temp => File.WriteAllText(temp, content, encoding ?? Utf8NoBom));

    public static void WriteAllLines(string path, IEnumerable<string> lines, Encoding? encoding = null) =>
        WriteThroughTemp(path, temp => File.WriteAllLines(temp, lines, encoding ?? Utf8NoBom));

    public static void WriteAllBytes(string path, byte[] bytes) =>
        WriteThroughTemp(path, temp => File.WriteAllBytes(temp, bytes));

    /// <summary>
    /// Читает текстовый файл с короткими повторами на случай одновременной подмены
    /// соседним процессом или кратковременной блокировки защитником. Если файла нет —
    /// падает сразу без пауз.
    /// </summary>
    public static string ReadAllTextWithRetry(string path, int attempts = 5, int delayMs = 40)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                // Разрешаем совместное чтение, запись и переименование (FileShare.Delete):
                // File.ReadAllText открывает без FileShare.Delete и сам мешает атомарной
                // подмене File.Move(..., overwrite: true) из соседнего процесса.
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (attempt + 1 < attempts
                && ex is IOException or UnauthorizedAccessException
                && File.Exists(path))
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    private static void WriteThroughTemp(string path, Action<string> write)
    {
        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        bool moved = false;

        try
        {
            write(temp);
            MoveWithRetry(temp, path);
            moved = true;
        }
        finally
        {
            if (!moved)
                TryDelete(temp);
        }
    }

    private static void MoveWithRetry(string temp, string target)
    {
        // До 10 попыток с паузой 50 мс (до 450 мс) — хватает переждать чтение
        // соседним процессом (окно/надзор/nz) и сканирование Защитника Windows.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 9 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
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
