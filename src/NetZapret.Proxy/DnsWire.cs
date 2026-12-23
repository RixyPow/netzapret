using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace NetZapret.Proxy;

/// <summary>
/// Сообщения DNS в проводном формате: собрать запрос, разобрать ответ.
/// </summary>
/// <remarks>
/// Вручную, без сторонней библиотеки: заголовок в двенадцать байт, имя по меткам,
/// записи подряд. Разбор умеет сжатие имён — без него ответ почти любого резолвера
/// читался бы мусором.
/// </remarks>
public static class DnsWire
{
    public const ushort TypeA = 1;
    public const ushort TypeTxt = 16;

    /// <summary>Запрос с рекурсией; идентификатор случайный.</summary>
    public static byte[] Query(string name, ushort type)
    {
        ArgumentNullException.ThrowIfNull(name);

        var body = new List<byte>();
        ushort id = (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue + 1);

        body.AddRange([(byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0]);

        int wireLength = 0;

        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            if (label.Length == 0 || label.Length > 63)
                throw new ArgumentException($"недопустимая длина DNS-метки: «{label}»", nameof(name));

            foreach (char ch in label)
            {
                if (ch <= 0x20 || ch > 0x7E)
                    throw new ArgumentException($"недопустимый символ в DNS-имени: «{label}»", nameof(name));
            }

            wireLength += 1 + label.Length;
            // RFC 1035 §2.3.4: полное имя в проводном формате вместе с завершающим нулём ≤ 255 байт.
            if (wireLength + 1 > 255)
                throw new ArgumentException("имя DNS длиннее 255 байт", nameof(name));

            var bytes = Encoding.ASCII.GetBytes(label);
            body.Add((byte)bytes.Length);
            body.AddRange(bytes);
        }

        body.AddRange([0, (byte)(type >> 8), (byte)type, 0, 1]);

        return [.. body];
    }

    /// <summary>Разобранный ответ.</summary>
    public sealed record Answer(int Code, IReadOnlyList<IPAddress> Addresses, IReadOnlyList<string> Texts);

    /// <summary>Разбирает ответ; <c>null</c> — это не ответ DNS (или не совпал TxID, если передан).</summary>
    public static Answer? Parse(ReadOnlySpan<byte> message, ushort? expectedTransactionId = null)
    {
        if (message.Length < 12 || (message[2] & 0x80) == 0)
            return null;

        if (expectedTransactionId is { } expected
            && BinaryPrimitives.ReadUInt16BigEndian(message) != expected)
        {
            return null;
        }

        int code = message[3] & 0x0F;
        int questions = BinaryPrimitives.ReadUInt16BigEndian(message[4..]);
        int answers = BinaryPrimitives.ReadUInt16BigEndian(message[6..]);

        var addresses = new List<IPAddress>();
        var texts = new List<string>();
        int at = 12;

        try
        {
            for (int i = 0; i < questions; i++)
            {
                at = SkipName(message, at);
                if (at + 4 > message.Length)
                    return new Answer(code, addresses, texts);
                at += 4;
            }

            for (int i = 0; i < answers; i++)
            {
                at = SkipName(message, at);
                if (at + 10 > message.Length)
                    break;

                ushort type = BinaryPrimitives.ReadUInt16BigEndian(message[at..]);
                int length = BinaryPrimitives.ReadUInt16BigEndian(message[(at + 8)..]);
                if (at + 10 + length > message.Length)
                    break;

                var data = message.Slice(at + 10, length);

                if (type == TypeA && length == 4)
                {
                    addresses.Add(new IPAddress(data));
                }
                else if (type == TypeTxt)
                {
                    // TXT — одна или несколько строк с длиной впереди.
                    // Битую запись с обрезанным хвостом отбрасываем целиком, не выдавая обрывок.
                    var text = new StringBuilder();
                    bool complete = true;

                    for (int j = 0; j < data.Length;)
                    {
                        int part = data[j];
                        if (j + 1 + part > data.Length)
                        {
                            complete = false;
                            break;
                        }

                        text.Append(Encoding.ASCII.GetString(data.Slice(j + 1, part)));
                        j += part + 1;
                    }

                    if (complete)
                        texts.Add(text.ToString());
                }

                at += 10 + length;
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            // Обрезанный ответ: что успели прочитать — то и есть.
        }

        return new Answer(code, addresses, texts);
    }

    /// <summary>Пропускает имя, включая сжатое ссылкой.</summary>
    private static int SkipName(ReadOnlySpan<byte> message, int at)
    {
        int labels = 0;
        int wireLength = 0;

        while (true)
        {
            if (at < 0 || at >= message.Length)
                throw new ArgumentOutOfRangeException(nameof(at));

            byte length = message[at];

            if (length == 0)
                return at + 1;

            // Ссылка — два байта, и имя на ней кончается.
            // Указатель не может ссылаться на заголовок (< 12), на себя или за конец пакета.
            if ((length & 0xC0) == 0xC0)
            {
                if (at + 2 > message.Length)
                    throw new ArgumentOutOfRangeException(nameof(at));

                int target = ((length & 0x3F) << 8) | message[at + 1];
                if (target < 12 || target >= message.Length || target == at)
                    throw new ArgumentOutOfRangeException(nameof(at));

                return at + 2;
            }

            // Биты 01 и 10 зарезервированы RFC 1035 — битая метка.
            if ((length & 0xC0) != 0)
                throw new ArgumentOutOfRangeException(nameof(at));

            wireLength += length + 1;
            if (++labels > 127 || wireLength >= 255 || at + 1 + length > message.Length)
                throw new ArgumentOutOfRangeException(nameof(at));

            at += length + 1;
        }
    }
}
