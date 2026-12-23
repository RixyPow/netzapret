using System.Text;

namespace NetZapret.Proxy;

/// <summary>
/// Запись HTTPS имени с конфигурацией ECH: какое имя браузер покажет
/// провайдеру вместо настоящего.
/// </summary>
/// <remarks>
/// <para>
/// С ECH (Encrypted Client Hello) настоящее имя в приветствии зашифровано,
/// а открытым стоит общее имя из конфигурации — у Cloudflare это
/// <c>cloudflare-ech.com</c>. Провайдер режет по открытому имени, и сайт,
/// закрытый для пробы с настоящим именем, в браузере с ECH открывается, —
/// а рецепт десинка ему нужен не на своё имя, а на общее (ntc.party,
/// zapret-Checker, №88–98: lostfilm.tv открылся, когда в список добавили
/// cloudflare-ech.com). Проба ECH не шлёт, и её вердикт о браузере
/// с включённым DoH не говорил ничего.
/// </para>
/// <para>
/// Конфигурация — поле <c>ech=</c> записи HTTPS (RFC 9460), base64
/// списка ECHConfig (draft-ietf-tls-esni): у версии <c>0xfe0d</c> общее имя
/// стоит за ключом HPKE и наборами шифров. Разбирается только оно.
/// </para>
/// </remarks>
public static class EchRecord
{
    /// <summary>Версия ECHConfig, которую умеют браузеры и Cloudflare (draft-13 и далее).</summary>
    private const ushort Version = 0xfe0d;

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    });

    /// <summary>
    /// Общее имя из записи HTTPS имени; <c>null</c> — записи нет, ECH в ней
    /// нет или DoH не ответил.
    /// </summary>
    /// <param name="timeout">
    /// На весь вопрос, а не на каждый резолвер: резолверов четыре, и закрытому
    /// имени проверка и так платит секунды — ещё по четыре на каждый молчащий
    /// DoH она не должна.
    /// </param>
    public static async Task<string?> PublicNameAsync(string host, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);

            var record = await DohResolver.HttpsRecordAsync(host, SharedHttp, limit.Token).ConfigureAwait(false);

            return record is null ? null : PublicName(record);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Общее имя из текста записи HTTPS: «1 . alpn=h3,h2 ech=AEX+… ipv4hint=…».
    /// </summary>
    public static string? PublicName(string presentation)
    {
        if (string.IsNullOrWhiteSpace(presentation))
            return null;

        foreach (var field in presentation.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!field.StartsWith("ech=", StringComparison.OrdinalIgnoreCase))
                continue;

            var text = field[4..].Trim('"');

            try
            {
                return PublicNameOf(Convert.FromBase64String(text));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Общее имя первой знакомой конфигурации из списка ECHConfig; <c>null</c> — нет такой.
    /// </summary>
    internal static string? PublicNameOf(byte[] list)
    {
        // ECHConfigList: длина (2), затем конфигурации подряд —
        // version (2), length (2), contents.
        if (list.Length < 2)
            return null;

        int declared = (list[0] << 8) | list[1];
        if (declared == 0 || 2 + declared > list.Length)
            return null;

        int end = 2 + declared;
        int pos = 2;

        while (pos + 4 <= end)
        {
            int version = (list[pos] << 8) | list[pos + 1];
            int length = (list[pos + 2] << 8) | list[pos + 3];
            int body = pos + 4;

            if (body + length > end)
                return null;

            if (version == Version && NameOf(list, body, body + length) is { } name)
                return name;

            pos = body + length;
        }

        return null;
    }

    /// <summary>
    /// Общее имя из contents конфигурации версии <see cref="Version"/>:
    /// config_id (1), kem_id (2), public_key (2+n), cipher_suites (2+n),
    /// maximum_name_length (1), public_name (1+n), extensions (2+n).
    /// </summary>
    private static string? NameOf(byte[] list, int pos, int end)
    {
        pos += 1 + 2;

        // public_key не может быть пустым; cipher_suites состоит из 4-байтовых пар (kdf_id, aead_id).
        if (!Skip16(list, ref pos, end, out int keyLength) || keyLength == 0)
            return null;

        if (!Skip16(list, ref pos, end, out int suitesLength) || suitesLength < 4 || (suitesLength & 3) != 0)
            return null;

        // maximum_name_length (1).
        pos += 1;

        if (pos >= end)
            return null;

        int nameLength = list[pos];
        pos += 1;

        if (nameLength == 0 || pos + nameLength > end)
            return null;

        var name = Encoding.ASCII.GetString(list, pos, nameLength);
        pos += nameLength;

        // За именем обязательно идёт вектор extensions (2+n), доходящий ровно до конца ECHConfig.
        if (!Skip16(list, ref pos, end, out _) || pos != end)
            return null;

        return IsValidPublicName(name) ? name : null;
    }

    /// <summary>Проверяет синтаксис DNS-имени public_name (непустые ASCII-метки без ведущих/хвостовых точек и дефисов).</summary>
    private static bool IsValidPublicName(string name)
    {
        if (name.Length is 0 or > 255 || name[0] == '.' || name[^1] == '.')
            return false;

        int labelLen = 0;

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == '.')
            {
                if (labelLen == 0 || labelLen > 63 || name[i - 1] == '-')
                    return false;

                labelLen = 0;
                continue;
            }

            if (c == '-')
            {
                if (labelLen == 0)
                    return false;
            }
            else if (!char.IsAsciiLetterOrDigit(c))
            {
                return false;
            }

            labelLen++;
        }

        return labelLen is > 0 and <= 63 && name[^1] != '-';
    }

    /// <summary>Пропускает поле с двухбайтовой длиной; <c>false</c> — вышли за край.</summary>
    private static bool Skip16(byte[] list, ref int pos, int end, out int length)
    {
        length = 0;
        if (pos + 2 > end)
            return false;

        length = (list[pos] << 8) | list[pos + 1];
        pos += 2 + length;

        return pos <= end;
    }
}
