// Поддержка reuse-settings (Mihomo) и downloadSettings/download для split XHTTP
// частично основана на Aclerr/netzapret-sub-ua-bridge (MIT License, Copyright (c) 2026 Acler).

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetZapret.Subscriptions;

/// <summary>
/// Настройки транспорта XHTTP сверх пути и Host — в именах sing-box.
/// </summary>
/// <remarks>
/// <para>
/// Xray пишет их в верблюжьем регистре — полями <c>xhttpSettings</c> или
/// внутри <c>extra</c>, а в ссылке тем же <c>extra</c> одной строкой JSON.
/// Сборка extended ждёт те же настройки, но через подчёркивание.
/// </para>
/// <para>
/// Без них сервер не отвечает вовсе. Замер 23.09 на подписке из девяти
/// серверов XHTTP: все в <c>extra</c> требуют <c>xPaddingBytes: "1"</c>,
/// а мы писали <c>100-1000</c>, и сервер отвергал каждый запрос за 0,1 с —
/// через движок все девять молчали, а TCP и TLS до них проходили.
/// С набивкой из подписки ответили три из трёх проверенных.
/// </para>
/// <para>
/// Переводим только известные поля. Незнакомое поле sing-box не пропускает,
/// а отвергает весь конфиг — и лёг бы туннель целиком, а не один сервер.
/// </para>
/// </remarks>
public static class XhttpSettings
{
    private enum Kind
    {
        /// <summary>Диапазон: «1», «2-4». Число оставляем числом.</summary>
        Range,
        Number,
        Flag,
        Text,
    }

    private static readonly (string Xray, string SingBox, Kind Kind)[] Fields =
    [
        ("xPaddingBytes", "x_padding_bytes", Kind.Range),
        ("noGRPCHeader", "no_grpc_header", Kind.Flag),
        ("noSSEHeader", "no_sse_header", Kind.Flag),
        ("scMaxEachPostBytes", "sc_max_each_post_bytes", Kind.Range),
        ("scMinPostsIntervalMs", "sc_min_posts_interval_ms", Kind.Range),
        ("scMaxBufferedPosts", "sc_max_buffered_posts", Kind.Number),
        ("scStreamUpServerSecs", "sc_stream_up_server_secs", Kind.Range),
        ("xPaddingObfsMode", "x_padding_obfs_mode", Kind.Flag),
        ("xPaddingKey", "x_padding_key", Kind.Text),
        ("xPaddingHeader", "x_padding_header", Kind.Text),
        ("xPaddingPlacement", "x_padding_placement", Kind.Text),
        ("xPaddingMethod", "x_padding_method", Kind.Text),
        ("uplinkHTTPMethod", "uplink_http_method", Kind.Text),
        ("sessionPlacement", "session_placement", Kind.Text),
        ("sessionKey", "session_key", Kind.Text),
        ("seqPlacement", "seq_placement", Kind.Text),
        ("seqKey", "seq_key", Kind.Text),
        ("uplinkDataPlacement", "uplink_data_placement", Kind.Text),
        ("uplinkDataKey", "uplink_data_key", Kind.Text),
        ("uplinkChunkSize", "uplink_chunk_size", Kind.Range),
    ];

    private static readonly (string Xray, string SingBox, Kind Kind)[] XmuxFields =
    [
        ("maxConcurrency", "max_concurrency", Kind.Range),
        ("maxConnections", "max_connections", Kind.Range),
        ("cMaxReuseTimes", "c_max_reuse_times", Kind.Range),
        ("hMaxRequestTimes", "h_max_request_times", Kind.Range),
        ("hMaxReusableSecs", "h_max_reusable_secs", Kind.Range),
        ("hKeepAlivePeriod", "h_keep_alive_period", Kind.Number),
    ];

    /// <summary>Режимы, которые сборка extended принимает.</summary>
    /// <remarks>Прочее она отвергает вместе с конфигом.</remarks>
    public static string? Mode(string? mode) =>
        mode?.Trim().ToLowerInvariant() is ("auto" or "packet-up" or "stream-up" or "stream-one") and var clean
            ? clean
            : null;

    /// <summary>
    /// Из <c>extra</c> ссылки — строки JSON в именах Xray.
    /// </summary>
    public static string? FromXrayText(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
            return null;

        try
        {
            using var document = JsonDocument.Parse(extra);
            return FromXray(document.RootElement);
        }
        catch (JsonException)
        {
            // Испорченный extra — не повод терять сервер: с набивкой
            // по умолчанию он хотя бы попробует.
            return null;
        }
    }

    /// <summary>
    /// Из секции <c>xhttpSettings</c> конфига Xray: поля лежат и в ней самой,
    /// и во вложенном <c>extra</c>, который важнее.
    /// </summary>
    public static string? FromXraySection(JsonElement section)
    {
        if (section.ValueKind != JsonValueKind.Object)
            return null;

        var result = Translate(section, Fields, XmuxFields, xray: true) ?? new JsonObject();

        if (section.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Object
            && Translate(extra, Fields, XmuxFields, xray: true) is { } inner)
        {
            foreach (var (key, value) in inner)
                result[key] = value?.DeepClone();
        }

        return result.Count == 0 ? null : result.ToJsonString();
    }

    /// <summary>Из <c>extra</c>, уже разобранного.</summary>
    public static string? FromXray(JsonElement extra) =>
        Translate(extra, Fields, XmuxFields, xray: true)?.ToJsonString();

    /// <summary>
    /// Из транспорта sing-box: имена те же, но отсев тот же — поле, которого
    /// не знает наша сборка, уронило бы конфиг.
    /// </summary>
    public static string? FromSingBox(JsonElement transport) =>
        Translate(transport, Fields, XmuxFields, xray: false)?.ToJsonString();

    private const string DefaultDownloadPadding = "100-1000";

    // Те же имена отпечатков uTLS, что знает sing-box 1.14 (проверено sing-box check).
    private static readonly HashSet<string> KnownFingerprints = new(StringComparer.Ordinal)
    {
        "chrome", "chrome_psk", "chrome_psk_shuffle", "chrome_padding_psk_shuffle",
        "chrome_pq", "chrome_pq_psk", "firefox", "edge", "safari", "360", "qq",
        "ios", "android", "random", "randomized",
    };

    private static JsonObject? Translate(
        JsonElement source,
        (string Xray, string SingBox, Kind Kind)[] fields,
        (string Xray, string SingBox, Kind Kind)[] xmuxFields,
        bool xray,
        bool allowDownload = true)
    {
        if (source.ValueKind != JsonValueKind.Object)
            return null;

        var result = new JsonObject();

        foreach (var (xrayName, singName, kind) in fields)
        {
            if (source.TryGetProperty(xray ? xrayName : singName, out var value)
                && Convert(value, kind) is { } converted)
            {
                result[singName] = converted;
            }
        }

        // Набивку выключить нельзя: движок на нуле отвергает конфиг.
        // Пусть лучше останется своя по умолчанию.
        if (result["x_padding_bytes"] is JsonValue padding && IsZero(padding))
            result.Remove("x_padding_bytes");

        if (TryGetObject(source, "headers") is { } headers)
        {
            var copy = new JsonObject();

            foreach (var header in headers.EnumerateObject())
            {
                // Host заголовком движок не принимает: для него есть своё поле.
                if (header.Value.ValueKind == JsonValueKind.String
                    && !header.Name.Equals("host", StringComparison.OrdinalIgnoreCase)
                    && header.Value.GetString() is { Length: > 0 } headerValue)
                {
                    copy[header.Name] = headerValue;
                }
            }

            if (copy.Count > 0)
                result["headers"] = copy;
        }

        // В Mihomo/Clash YAML блок мультиплексирования XHTTP называется reuse-settings
        // (в camelCase — reuseSettings), а в Xray и sing-box — xmux.
        var xmuxSource = TryGetObject(source, "xmux")
            ?? TryGetObject(source, "reuseSettings")
            ?? TryGetObject(source, "reuse_settings");

        if (xmuxSource is { } xmux
            && Translate(xmux, xmuxFields, [], xray, allowDownload: false) is { Count: > 0 } mux)
        {
            SanitizeXmux(mux);
            if (mux.Count > 0)
                result["xmux"] = mux;
        }

        // Раздельный канал скачивания (split XHTTP: downloadSettings / download_settings / download).
        if (allowDownload)
        {
            var downloadSource = TryGetObject(source, "downloadSettings")
                ?? TryGetObject(source, "download_settings")
                ?? TryGetObject(source, "download");

            if (downloadSource is { } dl && BuildDownload(dl, xray) is { Count: > 0 } downloadObj)
                result["download"] = downloadObj;
        }

        return result.Count == 0 ? null : result;
    }

    /// <summary>
    /// Устраняет несовместимость полей <c>xmux</c>, на которой <c>sing-box-extended</c>
    /// роняет весь конфиг: <c>max_connections</c> и <c>max_concurrency</c> взаимоисключающие
    /// (замер <c>sing-box 1.14.10-extended-2.7.6 check</c> 02.01.2027). Если указаны оба,
    /// убираем нулевой, а при двух ненулевых оставляем <c>max_concurrency</c>.
    /// </summary>
    private static void SanitizeXmux(JsonObject mux)
    {
        if (!mux.ContainsKey("max_concurrency") || !mux.ContainsKey("max_connections"))
            return;

        bool concZero = mux["max_concurrency"] is JsonValue cVal && IsZero(cVal);
        bool connZero = mux["max_connections"] is JsonValue nVal && IsZero(nVal);

        if (concZero && !connZero)
            mux.Remove("max_concurrency");
        else
            mux.Remove("max_connections");
    }

    /// <summary>
    /// Собирает безопасный блок <c>transport.download</c> для <c>sing-box-extended</c>.
    /// При невалидной конфигурации REALITY (нет 32-байтного ключа) возвращает <c>null</c>,
    /// чтобы битый блок не уронил запуск всего туннеля.
    /// </summary>
    private static JsonObject? BuildDownload(JsonElement source, bool xray)
    {
        if (source.ValueKind != JsonValueKind.Object)
            return null;

        var result = new JsonObject();

        var server = TryGetString(source, "server") ?? TryGetString(source, "address");
        if (!string.IsNullOrWhiteSpace(server))
            result["server"] = server.Trim();

        var port = TryGetPort(source, "server_port")
            ?? TryGetPort(source, "serverPort")
            ?? TryGetPort(source, "port");
        if (port is > 0)
            result["server_port"] = port.Value;

        var xhttpSource = TryGetObject(source, "xhttpSettings")
            ?? TryGetObject(source, "xhttpOpts")
            ?? TryGetObject(source, "xhttp_settings")
            ?? source;

        var host = TryGetString(xhttpSource, "host") ?? TryGetString(source, "host");
        if (!string.IsNullOrWhiteSpace(host))
            result["host"] = host.Trim();

        var path = TryGetString(xhttpSource, "path") ?? TryGetString(source, "path");
        if (!string.IsNullOrWhiteSpace(path) && !ProxyServer.HasBrokenEscape(path.Trim()))
            result["path"] = path.Trim();

        // Переносим известные поля XHTTP из самого блока и вложенного extra.
        MergeDownloadFields(xhttpSource, result, xray);
        if (TryGetObject(xhttpSource, "extra") is { } nestedExtra)
            MergeDownloadFields(nestedExtra, result, xray);

        if (TryGetObject(xhttpSource, "headers") is { } headers)
        {
            var copy = new JsonObject();
            foreach (var prop in headers.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && !prop.Name.Equals("host", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.GetString() is { Length: > 0 } hVal)
                {
                    copy[prop.Name] = hVal;
                }
            }

            if (copy.Count > 0)
                result["headers"] = copy;
        }

        var xmuxSource = TryGetObject(xhttpSource, "xmux")
            ?? TryGetObject(xhttpSource, "reuseSettings")
            ?? TryGetObject(xhttpSource, "reuse_settings")
            ?? TryGetObject(source, "xmux")
            ?? TryGetObject(source, "reuseSettings")
            ?? TryGetObject(source, "reuse_settings");

        if (xmuxSource is { } xmuxElem
            && Translate(xmuxElem, XmuxFields, [], xray, allowDownload: false) is { Count: > 0 } xmuxObj)
        {
            SanitizeXmux(xmuxObj);
            if (xmuxObj.Count > 0)
                result["xmux"] = xmuxObj;
        }

        if (!TryBuildDownloadTls(source, out var tlsObj))
            return null;

        if (tlsObj is not null)
            result["tls"] = tlsObj;

        if (result.Count == 0)
            return null;

        // sing-box-extended отвергает download с нулевой или отсутствующей набивкой.
        if (result["x_padding_bytes"] is not JsonValue padVal || IsZero(padVal))
            result["x_padding_bytes"] = DefaultDownloadPadding;

        return result;
    }

    private static void MergeDownloadFields(JsonElement source, JsonObject target, bool xray)
    {
        if (source.ValueKind != JsonValueKind.Object)
            return;

        foreach (var (xrayName, singName, kind) in Fields)
        {
            JsonElement value;
            bool found = xray
                ? (TryGetPropertyIgnoreCase(source, xrayName, out value) || TryGetPropertyIgnoreCase(source, singName, out value))
                : (TryGetPropertyIgnoreCase(source, singName, out value) || TryGetPropertyIgnoreCase(source, xrayName, out value));

            if (found && Convert(value, kind) is { } converted)
                target[singName] = converted;
        }

        if (target["x_padding_bytes"] is JsonValue padding && IsZero(padding))
            target.Remove("x_padding_bytes");
    }

    /// <summary>
    /// Строит TLS/REALITY для <c>transport.download</c>. Возвращает <c>false</c>, если запрошен
    /// REALITY без валидного 32-байтного <c>public_key</c> (иначе <c>sing-box</c> отклонит весь конфиг).
    /// </summary>
    private static bool TryBuildDownloadTls(JsonElement source, out JsonObject? tls)
    {
        tls = null;

        var security = TryGetString(source, "security")?.Trim().ToLowerInvariant();
        var existingTls = TryGetObject(source, "tls");

        if (existingTls is { } tlsElem)
        {
            var result = new JsonObject();
            bool enabled = TryGetBool(tlsElem, "enabled") ?? true;
            var realityElem = TryGetObject(tlsElem, "reality");
            bool realityEnabled = realityElem is { } re && (TryGetBool(re, "enabled") ?? true);

            result["enabled"] = enabled || realityEnabled;

            var sni = TryGetString(tlsElem, "server_name") ?? TryGetString(tlsElem, "serverName");
            if (!string.IsNullOrWhiteSpace(sni))
                result["server_name"] = sni.Trim();

            if (TryGetBool(tlsElem, "insecure") == true || TryGetBool(tlsElem, "allowInsecure") == true)
                result["insecure"] = true;

            if (TryGetAlpn(tlsElem) is { Count: > 0 } alpn)
                result["alpn"] = alpn;

            string? fp = null;
            if (TryGetObject(tlsElem, "utls") is { } utlsElem && (TryGetBool(utlsElem, "enabled") ?? true))
                fp = NormalizeFingerprint(TryGetString(utlsElem, "fingerprint"));

            if (realityEnabled && realityElem is { } realitySrc)
            {
                var pbk = TryGetString(realitySrc, "public_key")
                    ?? TryGetString(realitySrc, "publicKey")
                    ?? TryGetString(realitySrc, "password");

                if (!ProxyServer.IsRealityKey(pbk))
                    return false;

                var reality = new JsonObject
                {
                    ["enabled"] = true,
                    ["public_key"] = pbk!.Trim(),
                };

                var sid = TryGetString(realitySrc, "short_id") ?? TryGetString(realitySrc, "shortId");
                if (!string.IsNullOrWhiteSpace(sid))
                    reality["short_id"] = sid.Trim();

                if (TryGetBool(realitySrc, "support_x25519mlkem768") == true
                    || !string.IsNullOrWhiteSpace(TryGetString(realitySrc, "mldsa65Verify")))
                {
                    reality["support_x25519mlkem768"] = true;
                }

                result["reality"] = reality;

                // Для REALITY sing-box-extended жёстко требует включённый uTLS (замер 02.01.2027:
                // без utls падает с «xhttp: uTLS is required by reality client»).
                result["utls"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["fingerprint"] = fp ?? "firefox",
                };
            }
            else if (fp is not null)
            {
                result["utls"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["fingerprint"] = fp,
                };
            }

            tls = result.Count > 0 ? result : null;
            return true;
        }

        if (security == "reality" || TryGetObject(source, "realitySettings") is not null)
        {
            var rs = TryGetObject(source, "realitySettings");
            var pbk = (rs is { } r1 ? (TryGetString(r1, "publicKey") ?? TryGetString(r1, "password")) : null)
                ?? TryGetString(source, "publicKey")
                ?? TryGetString(source, "public_key");

            if (!ProxyServer.IsRealityKey(pbk))
                return false;

            var result = new JsonObject { ["enabled"] = true };
            var sni = (rs is { } r2 ? TryGetString(r2, "serverName") : null)
                ?? TryGetString(source, "serverName")
                ?? TryGetString(source, "sni");
            if (!string.IsNullOrWhiteSpace(sni))
                result["server_name"] = sni.Trim();

            var fp = NormalizeFingerprint(
                (rs is { } r3 ? TryGetString(r3, "fingerprint") : null)
                ?? TryGetString(source, "fingerprint"))
                ?? "firefox";

            result["utls"] = new JsonObject
            {
                ["enabled"] = true,
                ["fingerprint"] = fp,
            };

            var reality = new JsonObject
            {
                ["enabled"] = true,
                ["public_key"] = pbk!.Trim(),
            };

            var sid = (rs is { } r4 ? TryGetString(r4, "shortId") : null)
                ?? TryGetString(source, "shortId")
                ?? TryGetString(source, "short_id");
            if (!string.IsNullOrWhiteSpace(sid))
                reality["short_id"] = sid.Trim();

            if ((rs is { } r5 && !string.IsNullOrWhiteSpace(TryGetString(r5, "mldsa65Verify")))
                || TryGetBool(source, "support_x25519mlkem768") == true)
            {
                reality["support_x25519mlkem768"] = true;
            }

            result["reality"] = reality;
            tls = result;
            return true;
        }

        if (security == "tls" || TryGetObject(source, "tlsSettings") is not null)
        {
            var ts = TryGetObject(source, "tlsSettings");
            var result = new JsonObject { ["enabled"] = true };

            var sni = (ts is { } t1 ? TryGetString(t1, "serverName") : null)
                ?? TryGetString(source, "serverName")
                ?? TryGetString(source, "sni");
            if (!string.IsNullOrWhiteSpace(sni))
                result["server_name"] = sni.Trim();

            if ((ts is { } t2 && (TryGetBool(t2, "allowInsecure") == true || TryGetBool(t2, "insecure") == true))
                || TryGetBool(source, "allowInsecure") == true
                || TryGetBool(source, "insecure") == true)
            {
                result["insecure"] = true;
            }

            if (ts is { } t3 && TryGetAlpn(t3) is { Count: > 0 } alpn)
                result["alpn"] = alpn;

            var fp = NormalizeFingerprint(
                (ts is { } t4 ? TryGetString(t4, "fingerprint") : null)
                ?? TryGetString(source, "fingerprint"));
            if (fp is not null)
            {
                result["utls"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["fingerprint"] = fp,
                };
            }

            tls = result;
            return true;
        }

        return true;
    }

    private static string? NormalizeFingerprint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var name = raw.Trim().ToLowerInvariant();
        if (name == "randomizednoalpn")
            return "randomized";

        return KnownFingerprints.Contains(name) ? name : null;
    }

    private static JsonArray? TryGetAlpn(JsonElement parent)
    {
        if (!TryGetPropertyIgnoreCase(parent, "alpn", out var prop) || prop.ValueKind != JsonValueKind.Array)
            return null;

        var arr = new JsonArray();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                arr.Add(s.Trim());
        }

        return arr.Count > 0 ? arr : null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static JsonElement? TryGetObject(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.Object ? el : null;

    private static string? TryGetString(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? TryGetPort(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el))
            return null;

        int port = el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0,
        };

        return port is > 0 and <= 65535 ? port : null;
    }

    private static bool? TryGetBool(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var el)
            ? el.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static JsonNode? Convert(JsonElement value, Kind kind) => (kind, value.ValueKind) switch
    {
        (Kind.Range, JsonValueKind.Number) when value.TryGetInt64(out var rangeNum) && rangeNum >= 0 => JsonValue.Create(rangeNum),
        (Kind.Range, JsonValueKind.String) when NormalizeRange(value.GetString()) is { } rangeText => JsonValue.Create(rangeText),

        // Xray пишет диапазон и объектом.
        (Kind.Range, JsonValueKind.Object)
            when value.TryGetProperty("from", out var from) && value.TryGetProperty("to", out var to)
                && from.ValueKind == JsonValueKind.Number && to.ValueKind == JsonValueKind.Number
                && from.TryGetInt64(out var fromNum) && to.TryGetInt64(out var toNum)
                && fromNum >= 0 && toNum >= fromNum
            => JsonValue.Create($"{fromNum}-{toNum}"),

        (Kind.Number, JsonValueKind.Number) when value.TryGetInt64(out var number) => JsonValue.Create(number),
        (Kind.Number, JsonValueKind.String) when long.TryParse(value.GetString(), out var number) => JsonValue.Create(number),
        (Kind.Flag, JsonValueKind.True) => JsonValue.Create(true),
        (Kind.Flag, JsonValueKind.False) => JsonValue.Create(false),
        (Kind.Text, JsonValueKind.String) when value.GetString() is { Length: > 0 } text => JsonValue.Create(text),
        _ => null,
    };

    /// <summary>Проверяет строковый диапазон вида «1» или «10-20», чтобы невалидный текст не уронил конфиг sing-box.</summary>
    private static string? NormalizeRange(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();
        int dash = text.IndexOf('-');
        if (dash < 0)
        {
            return long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var single)
                ? single.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }

        if (dash == 0 || dash == text.Length - 1)
            return null;

        return long.TryParse(text[..dash].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var low)
            && long.TryParse(text[(dash + 1)..].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var high)
            && high >= low
            ? $"{low}-{high}"
            : null;
    }

    private static bool IsZero(JsonValue value) =>
        value.TryGetValue<long>(out var number) ? number <= 0
        : value.TryGetValue<string>(out var text) && (text.Trim() is "0" or "0-0" || text.TrimStart().StartsWith('-'));
}
