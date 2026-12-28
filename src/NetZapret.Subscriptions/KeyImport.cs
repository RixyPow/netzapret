using ZXing;
using ZXing.Common;

namespace NetZapret.Subscriptions;

/// <summary>Что нашлось во вставленном: ключи, ссылка подписки, тело файла подписки или ничего.</summary>
/// <param name="Keys">Ключи — уже в виде строк для «Отдельных ключей».</param>
/// <param name="SubscriptionUrl">Ссылка подписки, обёртки клиентов уже развёрнуты.</param>
/// <param name="Problem">Почему не нашлось ничего — словами для строки состояния, без самой ссылки.</param>
/// <param name="Note">Оговорка к найденным ключам — например, маскировка AmneziaWG, которой движок не знает.</param>
/// <param name="SubscriptionBody">Готовое тело подписки (mihomo YAML, Xray JSON, base64) — кладётся отдельной локальной подпиской.</param>
/// <param name="ServerCount">Сколько всего серверов нашлось в <paramref name="SubscriptionBody"/>.</param>
/// <param name="UsableCount">Сколько серверов из <paramref name="SubscriptionBody"/> поддерживает sing-box.</param>
/// <param name="SubscriptionFormat">Короткое имя формата для подписи в окне добавления.</param>
/// <param name="SubscriptionUrls">Внешние ссылки подписок, найденные внутри конфига (например, <c>proxy-providers:</c> в mihomo YAML).</param>
public sealed record ImportFound(
    IReadOnlyList<string> Keys,
    string? SubscriptionUrl,
    string? Problem,
    string? Note = null,
    string? SubscriptionBody = null,
    int ServerCount = 0,
    int UsableCount = 0,
    string? SubscriptionFormat = null,
    IReadOnlyList<MihomoProxyProvider>? SubscriptionUrls = null);

/// <summary>
/// Ключи и подписки из буфера, файла и QR-кода.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 01.10: «ключ из буфера или по QR можно». Ключи раздают
/// по-разному: строкой в боте, QR-кодом на сайте продавца, файлом .conf
/// у WireGuard и AmneziaVPN. Добавлять всё это прежде можно было только
/// вставкой в поле, а QR и файл — никак.
/// </para>
/// <para>
/// Файл .conf превращается в ссылку <c>wireguard://</c>
/// (<see cref="WireGuardConf.ToLink"/>) и дальше живёт обычным ключом:
/// хранится, показывается и убирается так же. Ключ AmneziaVPN <c>vpn://</c>
/// (<see cref="AmneziaKey"/>) — тоже.
/// </para>
/// </remarks>
public static class KeyImport
{
    /// <param name="text">Вставленный текст или содержимое файла.</param>
    /// <param name="name">Имя для сервера из файла .conf — обычно имя файла.</param>
    public static ImportFound FromText(string? text, string? name = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new([], null, "пусто");

        if (WireGuardConf.Looks(text))
        {
            return WireGuardConf.TryParse(text, name, out var server, out var error)
                ? Found([WireGuardConf.ToLink(server!)])
                : new([], null, "файл WireGuard не разбирается: " + error);
        }

        // Ключ AmneziaVPN живёт дальше так же, как файл .conf, — ссылкой
        // wireguard:// (обсуждение №40). Обычные ключи рядом с ним не теряются.
        if (AmneziaKey.Looks(text))
        {
            var links = new List<string>();
            string? problem = null;

            foreach (var key in AmneziaKey.Find(text))
            {
                if (AmneziaKey.TryParse(key, name, out var servers, out var error))
                    links.AddRange(servers.Select(WireGuardConf.ToLink));
                else
                    problem ??= error;
            }

            links.AddRange(KeyRing.Split(text));

            return links.Count > 0
                ? Found(links)
                : new([], null, "ключ AmneziaVPN не разбирается: " + (problem ?? "ключа vpn:// не нашлось"));
        }

        var trimmed = text.Trim().TrimStart('\uFEFF').Trim();

        // Готовые файлы подписок (mihomo / Clash Meta YAML, Xray JSON) проверяются до
        // разбора ключей и ссылок: внутри rules / proxy-groups могут встречаться URL.
        if (XrayConfigParser.LooksLikeConfig(trimmed))
            return ParseLocalSubscription(trimmed, "Xray JSON");

        if (MihomoConfigParser.LooksLikeConfig(trimmed))
            return ParseMihomoSubscription(trimmed);

        var keys = KeyRing.Split(text);

        if (keys.Count > 0)
            return Found(keys);

        var line = trimmed;

        if (SubscriptionClient.IsEncryptedHapp(line))
            return new([], null, SubscriptionClient.EncryptedHappMessage);

        if (!line.Contains(' ') && Uri.TryCreate(line, UriKind.Absolute, out var uri))
        {
            var unwrapped = SubscriptionClient.Unwrap(uri);

            if (unwrapped.Scheme == Uri.UriSchemeHttp || unwrapped.Scheme == Uri.UriSchemeHttps)
                return new([], unwrapped.AbsoluteUri, null);
        }

        // Base64-подписка файлом или из буфера (без «://» в открытом виде).
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            if (Base64.DecodeToString(trimmed)?.Trim().TrimStart('\uFEFF').Trim() is { Length: > 0 } decoded
                && MihomoConfigParser.LooksLikeConfig(decoded))
            {
                return ParseMihomoSubscription(decoded);
            }

            var (servers, _) = SubscriptionParser.ParseBody(trimmed);

            if (servers.Count > 0)
            {
                return new([], null, null,
                    SubscriptionBody: trimmed,
                    ServerCount: servers.Count,
                    UsableCount: servers.Count(s => s.IsUsableOutbound),
                    SubscriptionFormat: "подписка");
            }
        }

        return new([], null, "ни ключей, ни ссылки подписки");
    }

    private static ImportFound ParseMihomoSubscription(string body)
    {
        var parsed = MihomoConfigParser.ParseDetailed(body);

        if (parsed.Servers.Count > 0)
        {
            return new([], null, null,
                SubscriptionBody: body,
                ServerCount: parsed.Servers.Count,
                UsableCount: parsed.Servers.Count(s => s.IsUsableOutbound),
                SubscriptionFormat: "mihomo / Clash Meta",
                SubscriptionUrls: parsed.Providers.Count > 0 ? parsed.Providers : null);
        }

        if (parsed.Providers.Count == 1)
        {
            return new([], parsed.Providers[0].Url, null,
                Note: parsed.Providers[0].Name,
                SubscriptionFormat: "mihomo / Clash Meta (proxy-providers)",
                SubscriptionUrls: parsed.Providers);
        }

        if (parsed.Providers.Count > 1)
        {
            return new([], null, null,
                SubscriptionFormat: "mihomo / Clash Meta (proxy-providers)",
                SubscriptionUrls: parsed.Providers);
        }

        return new([], null,
            "файл mihomo / Clash Meta не разбирается: " + (parsed.Errors.FirstOrDefault() ?? "серверов нет"));
    }

    private static ImportFound ParseLocalSubscription(string body, string format)
    {
        var (servers, errors) = SubscriptionParser.ParseBody(body);

        if (servers.Count == 0)
        {
            return new([], null,
                $"файл {format} не разбирается: " + (errors.FirstOrDefault() ?? "серверов нет"));
        }

        return new([], null, null,
            SubscriptionBody: body,
            ServerCount: servers.Count,
            UsableCount: servers.Count(s => s.IsUsableOutbound),
            SubscriptionFormat: format);
    }

    /// <summary>
    /// Ключи — с оговоркой, если у AmneziaWG есть маскировка, которой движок не знает.
    /// </summary>
    /// <remarks>
    /// Такой сервер добавляется: параметры едут в ссылке и заработают, когда их
    /// узнает движок. Но молчать о них нельзя — без них сервер AmneziaWG
    /// рукопожатие не примет, и «не отвечает» выглядело бы загадкой (№40, 28.10).
    /// </remarks>
    private static ImportFound Found(IReadOnlyList<string> keys)
    {
        var notes = keys
            .Select(k => ProxyUriParser.TryParse(k, out var server, out _) && server!.IsEndpoint
                ? AmneziaSettings.Note(server.Extra)
                : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new(keys, null, null, notes.Count == 0 ? null : string.Join("; ", notes));
    }

    /// <summary>
    /// Текст QR-кода из картинки; <c>null</c> — кода нет или он не читается.
    /// </summary>
    /// <param name="bgra">Пиксели по четыре байта, синий-зелёный-красный-прозрачность.</param>
    /// <remarks>
    /// Пикселями, а не картинкой WPF: разбор — в библиотеке, где его зовут
    /// и окно, и тесты, а WPF здесь знать незачем. Снимок экрана с кодом
    /// в углу — частый случай, поэтому с «постараться сильнее».
    /// </remarks>
    public static string? ReadQr(byte[] bgra, int width, int height)
    {
        var source = new RGBLuminanceSource(bgra, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);

        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                PossibleFormats = [BarcodeFormat.QR_CODE],
            },
        };

        return reader.Decode(source)?.Text;
    }
}
