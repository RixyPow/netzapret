using System.Buffers.Binary;

namespace NetZapret.Core.Themes;

/// <summary>
/// Размер кадра видео mp4 — из заголовка, без проигрывателя.
/// </summary>
/// <remarks>
/// Нужен окну до того, как видео открылось: кисть фона и колонка арта
/// раскладываются по пропорциям кадра сразу при применении темы, а
/// проигрыватель узнаёт размер только после открытия файла, когда
/// раскладка уже сделана. Читается дорожка из moov → trak → tkhd: у звука
/// размер нулевой, у видео — ширина и высота в формате 16.16.
/// </remarks>
public static class VideoFile
{
    private const uint BoxMoov = 0x6D6F6F76; // "moov"
    private const uint BoxTrak = 0x7472616B; // "trak"
    private const uint BoxTkhd = 0x746B6864; // "tkhd"

    /// <summary>Предел числа коробок на один файл (защита от DoS-файлов с миллионами 8-байтных коробок).</summary>
    private const int MaxBoxes = 4096;

    /// <summary>Ширина и высота кадра; <c>null</c> — файл не читается или не mp4.</summary>
    public static (int Width, int Height)? FrameSize(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return FrameSize(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>То же по потоку — для проверки без файла.</summary>
    public static (int Width, int Height)? FrameSize(Stream stream)
    {
        if (stream is null || !stream.CanRead || !stream.CanSeek)
            return null;

        long length;
        try
        {
            length = stream.Length;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }

        if (length < 8)
            return null;

        int visited = 0;
        return Walk(stream, 0, length, depth: 0, ref visited);
    }

    private static (int Width, int Height)? Walk(Stream stream, long start, long end, int depth, ref int visited)
    {
        // В ISO BMFF видеодорожка лежит строго на уровне moov (0) → trak (1) → tkhd (2).
        if (depth > 2)
            return null;

        var header = new byte[16];
        long at = start;

        while (end - at >= 8)
        {
            if (++visited > MaxBoxes)
                return null;

            stream.Position = at;

            if (!Fill(stream, header, 8))
                return null;

            long size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
            int headerSize = 8;

            if (size == 1)
            {
                if (end - at < 16 || !Fill(stream, header, 8))
                    return null;

                ulong wide = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(0, 8));
                if (wide < 16 || wide > (ulong)(end - at))
                    return null;

                size = (long)wide;
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - at;
            }

            if (size < headerSize || size > end - at)
                return null;

            long body = at + headerSize;
            long boxEnd = at + size;

            if (depth == 0 && type == BoxMoov)
            {
                if (Walk(stream, body, boxEnd, depth + 1, ref visited) is { } found)
                    return found;
            }
            else if (depth == 1 && type == BoxTrak)
            {
                if (Walk(stream, body, boxEnd, depth + 1, ref visited) is { } found)
                    return found;
            }
            else if (depth == 2 && type == BoxTkhd && Track(stream, body, boxEnd) is { } frame)
            {
                return frame;
            }

            at = boxEnd;
        }

        return null;
    }

    private static (int Width, int Height)? Track(Stream stream, long body, long end)
    {
        if (end - body < 1)
            return null;

        stream.Position = body;
        var head = new byte[1];

        if (!Fill(stream, head, 1))
            return null;

        // В ISO/IEC 14496-12 допустимы только версии 0 (времена по 4 байта) и 1 (по 8 байт).
        if (head[0] is not (0 or 1))
            return null;

        long offset = head[0] == 1 ? 88 : 76;

        if (end - body < offset + 8)
            return null;

        stream.Position = body + offset;
        var size = new byte[8];

        if (!Fill(stream, size, 8))
            return null;

        int width = (int)(BinaryPrimitives.ReadUInt32BigEndian(size.AsSpan(0, 4)) >> 16);
        int height = (int)(BinaryPrimitives.ReadUInt32BigEndian(size.AsSpan(4, 4)) >> 16);

        return width > 0 && height > 0 ? (width, height) : null;
    }

    private static bool Fill(Stream stream, byte[] buffer, int count)
    {
        int read = 0;

        while (read < count)
        {
            int n = stream.Read(buffer, read, count - read);

            if (n <= 0)
                return false;

            read += n;
        }

        return true;
    }
}
