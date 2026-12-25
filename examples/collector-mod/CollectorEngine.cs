using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using NetZapret.ModApi;

namespace NetZapret.CollectorMod;

/// <summary>Прогресс текущего этапа работы коллектора.</summary>
public sealed record CollectorProgress(
    string Stage,
    string Message,
    int Done,
    int Total,
    int AliveSoFar);

/// <summary>Итог чтения одного источника.</summary>
public sealed record CollectorSourceOutcome(
    string SourceId,
    int ParsedCount,
    string? Error);

/// <summary>Полный результат одного запуска коллектора.</summary>
public sealed record CollectorRunResult
{
    public bool Ok { get; init; }

    public string Summary { get; init; } = string.Empty;

    public int TotalParsed { get; init; }

    public int TotalUniqueUsable { get; init; }

    public int TotalProbed { get; init; }

    public int TotalAlive { get; init; }

    public int SavedCount { get; init; }

    public int RejectedBySingBoxCount { get; init; }

    public IReadOnlyList<CollectorSourceOutcome> SourceOutcomes { get; init; } = [];

    public IReadOnlyList<CollectorAliveItem> AliveItems { get; init; } = [];

    public IReadOnlyList<string> UnknownQueryKeys { get; init; } = [];
}

/// <summary>
/// Конвейер коллектора бесплатных конфигураций VPN:
/// скачивание/чтение источников → разбор и дедупликация через <see cref="IModProxyTools"/> →
/// балансировка кандидатов → этап 1 (пинг + страна) → этап 2 (опционально скорость) →
/// переименование по стране → проверка <c>sing-box check</c> → сохранение локальной подписки.
/// </summary>
public sealed class CollectorEngine
{
    private const int MaxSourceBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(15);

    public static HttpClient CreateDirectHttpClient() =>
        new(new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        })
        {
            Timeout = DownloadTimeout,
        };

    public async Task<CollectorRunResult> RunAsync(
        CollectorSettings settings,
        IModProxyTools tools,
        HttpClient http,
        IWebProxy? tunnelProxy = null,
        string? pastedText = null,
        Action<CollectorProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(http);

        var normalized = settings.Normalize();
        var enabledSources = normalized.Sources.Where(s => s.Enabled).ToList();
        bool hasPasted = !string.IsNullOrWhiteSpace(pastedText);

        if (enabledSources.Count == 0 && !hasPasted)
        {
            return new CollectorRunResult
            {
                Ok = false,
                Summary = "Нет ни одного включённого источника и не вставлен текст со ссылками.",
            };
        }

        onProgress?.Invoke(new CollectorProgress("fetch", "Читаю выбранные источники…", 0, Math.Max(1, enabledSources.Count), 0));

        var perSource = new List<(string SourceId, IReadOnlyList<ModProxyCandidate> Candidates)>();
        var outcomes = new List<CollectorSourceOutcome>(enabledSources.Count);
        var unknownKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalParsed = 0;

        if (hasPasted)
        {
            var parsed = tools.ParseContent(pastedText!, deduplicate: true);
            totalParsed += parsed.Candidates.Count;
            foreach (var k in parsed.UnknownQueryKeys)
                unknownKeys.Add(k);
            perSource.Add(("pasted", parsed.Candidates));
        }

        for (int i = 0; i < enabledSources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var src = enabledSources[i];
            onProgress?.Invoke(new CollectorProgress("fetch", $"Источник {i + 1}/{enabledSources.Count}: {src.Name}…", i, enabledSources.Count, 0));

            var (body, fetchError) = await FetchSourceAsync(src.Location, http, tunnelProxy, cancellationToken).ConfigureAwait(false);
            if (fetchError is not null || string.IsNullOrWhiteSpace(body))
            {
                outcomes.Add(new CollectorSourceOutcome(src.Id, 0, fetchError ?? "пустой ответ"));
                continue;
            }

            var parsed = tools.ParseContent(body, deduplicate: true);
            totalParsed += parsed.Candidates.Count;
            foreach (var k in parsed.UnknownQueryKeys)
                unknownKeys.Add(k);

            perSource.Add((src.Id, parsed.Candidates));
            outcomes.Add(new CollectorSourceOutcome(
                src.Id,
                parsed.Candidates.Count,
                parsed.Candidates.Count == 0 ? "серверов не найдено" : null));
        }

        var (selected, totalUniqueUsable) = SelectBalancedCandidates(perSource, normalized);

        if (selected.Count == 0)
        {
            return new CollectorRunResult
            {
                Ok = false,
                Summary = totalParsed == 0
                    ? "Источники не дали ни одного пригодного сервера."
                    : $"После фильтров не осталось кандидатов (разобрано {totalParsed}). Проверьте выбранные протоколы и фильтр TLS/REALITY.",
                TotalParsed = totalParsed,
                TotalUniqueUsable = totalUniqueUsable,
                SourceOutcomes = outcomes,
                UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }

        if (!tools.IsProbeAvailable)
        {
            return new CollectorRunResult
            {
                Ok = false,
                Summary = "Не найден движок sing-box.exe — проверить живость серверов невозможно.",
                TotalParsed = totalParsed,
                TotalUniqueUsable = totalUniqueUsable,
                SourceOutcomes = outcomes,
                UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }

        // Этап 1: быстрый пинг и (опционально) определение страны выхода.
        int stage1Done = 0;
        int stage1AliveCount = 0;
        var stage1Options = new ModProxyProbeOptions
        {
            MaxParallelism = normalized.Parallelism,
            RequestTimeoutMs = Math.Clamp(normalized.MaxLatencyMs, 1000, 5000),
            TotalTimeoutMs = Math.Clamp(normalized.MaxLatencyMs * 2 + 2500, 4000, 15_000),
            DetectCountry = normalized.DetectCountry,
            MeasureSpeed = false,
        };

        onProgress?.Invoke(new CollectorProgress(
            "probe-stage1",
            $"Этап 1: проверяю {selected.Count} кандидатов…",
            0,
            selected.Count,
            0));

        var stage1Results = await tools.ProbeManyAsync(
            selected,
            stage1Options,
            item =>
            {
                int done = Interlocked.Increment(ref stage1Done);
                int aliveNow = item.Alive
                    && item.LatencyMs <= normalized.MaxLatencyMs
                    && (!normalized.ExcludeRussia || !IsRussia(item.CountryCode))
                        ? Interlocked.Increment(ref stage1AliveCount)
                        : Volatile.Read(ref stage1AliveCount);
                onProgress?.Invoke(new CollectorProgress(
                    "probe-stage1",
                    $"Этап 1: проверено {done} из {selected.Count}, живых {aliveNow}",
                    done,
                    selected.Count,
                    aliveNow));
            },
            cancellationToken).ConfigureAwait(false);

        var survivors = stage1Results
            .Where(r => r.Alive
                && r.LatencyMs is { } ms && ms <= normalized.MaxLatencyMs
                && (!normalized.ExcludeRussia || !IsRussia(r.CountryCode)))
            .OrderBy(r => r.LatencyMs ?? int.MaxValue)
            .ToList();

        if (survivors.Count == 0)
        {
            int rawAlive = stage1Results.Count(r => r.Alive);
            var hint = rawAlive > 0 && normalized.ExcludeRussia
                ? $" ({rawAlive} живых отсеяны фильтром «Исключать выход РФ» или порогом пинга {normalized.MaxLatencyMs} мс)"
                : string.Empty;

            return new CollectorRunResult
            {
                Ok = false,
                Summary = $"Ни один из {selected.Count} проверенных кандидатов не прошёл отбор{hint}.",
                TotalParsed = totalParsed,
                TotalUniqueUsable = totalUniqueUsable,
                TotalProbed = selected.Count,
                TotalAlive = 0,
                SourceOutcomes = outcomes,
                UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }

        // Этап 2 (опционально): лёгкий замер скорости скачивания 512 КБ для лучших выживших.
        List<ModProxyProbeItemResult> ranked = survivors;
        if (normalized.MeasureSpeed)
        {
            int stage2Limit = Math.Min(survivors.Count, Math.Max(normalized.MaxAliveToKeep * 2, 10));
            var stage2Slice = survivors.Take(stage2Limit).ToList();
            var countryByIdentity = stage2Slice.ToDictionary(
                r => r.Candidate.Identity,
                r => r.CountryCode,
                StringComparer.Ordinal);
            var latencyByIdentity = stage2Slice.ToDictionary(
                r => r.Candidate.Identity,
                r => r.LatencyMs,
                StringComparer.Ordinal);

            int stage2Done = 0;
            int stage2Fast = 0;

            onProgress?.Invoke(new CollectorProgress(
                "probe-stage2",
                $"Этап 2: замер скорости для {stage2Slice.Count} лучших…",
                0,
                stage2Slice.Count,
                0));

            var stage2Options = new ModProxyProbeOptions
            {
                MaxParallelism = Math.Min(normalized.Parallelism, 4),
                RequestTimeoutMs = 4000,
                TotalTimeoutMs = 14_000,
                DetectCountry = false,
                MeasureSpeed = true,
                SpeedTestBytes = 524_288,
            };

            var stage2Results = await tools.ProbeManyAsync(
                stage2Slice.Select(r => r.Candidate).ToList(),
                stage2Options,
                item =>
                {
                    int done = Interlocked.Increment(ref stage2Done);
                    int fastNow = item.Alive && (item.DownloadMbps ?? 0) >= normalized.MinDownloadMbps
                        ? Interlocked.Increment(ref stage2Fast)
                        : Volatile.Read(ref stage2Fast);
                    onProgress?.Invoke(new CollectorProgress(
                        "probe-stage2",
                        $"Этап 2 (скорость): проверено {done} из {stage2Slice.Count}, быстрых {fastNow}",
                        done,
                        stage2Slice.Count,
                        fastNow));
                },
                cancellationToken).ConfigureAwait(false);

            ranked = stage2Results
                .Where(r => r.Alive && (r.DownloadMbps ?? 0) >= normalized.MinDownloadMbps)
                .Select(r => r with
                {
                    CountryCode = countryByIdentity.GetValueOrDefault(r.Candidate.Identity),
                    LatencyMs = r.LatencyMs ?? latencyByIdentity.GetValueOrDefault(r.Candidate.Identity),
                })
                .OrderByDescending(r => r.DownloadMbps ?? 0)
                .ThenBy(r => r.LatencyMs ?? int.MaxValue)
                .ToList();

            if (ranked.Count == 0)
            {
                return new CollectorRunResult
                {
                    Ok = false,
                    Summary = $"На этапе 2 ни один из {stage2Slice.Count} серверов не дал скорость ≥ {normalized.MinDownloadMbps:0.#} Мбит/с.",
                    TotalParsed = totalParsed,
                    TotalUniqueUsable = totalUniqueUsable,
                    TotalProbed = selected.Count,
                    TotalAlive = survivors.Count,
                    SourceOutcomes = outcomes,
                    UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
                };
            }
        }

        // Формируем топ лучших серверов с понятными именами (флаг, страна, протокол, пинг, скорость).
        var chosen = ranked.Take(normalized.MaxAliveToKeep).ToList();
        var usedTags = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var taggedPairs = new List<(ModProxyCandidate Candidate, string Tag)>(chosen.Count);
        var aliveItems = new List<CollectorAliveItem>(chosen.Count);

        foreach (var item in chosen)
        {
            var baseTag = FormatNodeTag(item);
            string tag;
            if (usedTags.TryGetValue(baseTag, out int count))
            {
                usedTags[baseTag] = count + 1;
                tag = $"{baseTag} #{count + 1}";
            }
            else
            {
                usedTags[baseTag] = 1;
                tag = baseTag;
            }

            taggedPairs.Add((item.Candidate, tag));
            aliveItems.Add(new CollectorAliveItem
            {
                Tag = tag,
                Protocol = item.Candidate.Protocol,
                Security = item.Candidate.Security,
                Host = item.Candidate.Host,
                Port = item.Candidate.Port,
                CountryCode = item.CountryCode,
                LatencyMs = item.LatencyMs ?? 0,
                DownloadMbps = item.DownloadMbps,
            });
        }

        onProgress?.Invoke(new CollectorProgress(
            "save",
            $"Проверяю {taggedPairs.Count} серверов через sing-box check и сохраняю подписку…",
            taggedPairs.Count,
            taggedPairs.Count,
            taggedPairs.Count));

        var validated = await tools.BuildValidatedSubscriptionBodyAsync(taggedPairs, cancellationToken).ConfigureAwait(false);
        if (validated.ValidCount == 0 || string.IsNullOrWhiteSpace(validated.Body))
        {
            return new CollectorRunResult
            {
                Ok = false,
                Summary = $"Все {taggedPairs.Count} отобранных серверов были отклонены проверкой sing-box check.",
                TotalParsed = totalParsed,
                TotalUniqueUsable = totalUniqueUsable,
                TotalProbed = selected.Count,
                TotalAlive = ranked.Count,
                RejectedBySingBoxCount = validated.RejectedCount,
                SourceOutcomes = outcomes,
                UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }

        var saved = tools.SaveOwnSubscription(
            normalized.SubscriptionName,
            validated.Body,
            normalized.EnableInVpnPool);

        if (!saved.Ok)
        {
            return new CollectorRunResult
            {
                Ok = false,
                Summary = "Не удалось сохранить подписку: " + saved.Message,
                TotalParsed = totalParsed,
                TotalUniqueUsable = totalUniqueUsable,
                TotalProbed = selected.Count,
                TotalAlive = ranked.Count,
                RejectedBySingBoxCount = validated.RejectedCount,
                SourceOutcomes = outcomes,
                UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }

        var rejectedNote = validated.RejectedCount > 0 ? $", отсеяно sing-box check: {validated.RejectedCount}" : string.Empty;
        var poolNote = normalized.EnableInVpnPool ? " (включена в пул VPN)" : " (выключена — включите на вкладке «VPN»)";
        var summary = $"Сохранено {saved.SavedCount} живых из {selected.Count} проверенных (всего разобрано {totalParsed}){rejectedNote}{poolNote}.";

        return new CollectorRunResult
        {
            Ok = true,
            Summary = summary,
            TotalParsed = totalParsed,
            TotalUniqueUsable = totalUniqueUsable,
            TotalProbed = selected.Count,
            TotalAlive = ranked.Count,
            SavedCount = saved.SavedCount,
            RejectedBySingBoxCount = validated.RejectedCount,
            SourceOutcomes = outcomes,
            AliveItems = aliveItems,
            UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    /// <summary>
    /// Фильтрует, дедуплицирует по <see cref="ModProxyCandidate.Identity"/> и распределяет
    /// квоту <see cref="CollectorSettings.MaxCandidatesPerRun"/> равномерно между источниками.
    /// </summary>
    public static (IReadOnlyList<ModProxyCandidate> Selected, int TotalUniqueUsable) SelectBalancedCandidates(
        IReadOnlyList<(string SourceId, IReadOnlyList<ModProxyCandidate> Candidates)> perSource,
        CollectorSettings settings)
    {
        var allowed = settings.AllowedProtocols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queues = new List<Queue<ModProxyCandidate>>(perSource.Count);
        int totalUsable = 0;

        foreach (var (_, list) in perSource)
        {
            var q = new Queue<ModProxyCandidate>();
            foreach (var c in list)
            {
                if (!c.IsUsable)
                    continue;

                if (!allowed.Contains(c.Protocol))
                    continue;

                if (settings.RequireTlsOrReality && NeedsTlsEncryption(c.Protocol) && IsUnencrypted(c.Security))
                    continue;

                if (!seen.Add(c.Identity))
                    continue;

                totalUsable++;
                q.Enqueue(c);
            }

            if (q.Count > 0)
                queues.Add(q);
        }

        var selected = new List<ModProxyCandidate>(Math.Min(totalUsable, settings.MaxCandidatesPerRun));
        while (selected.Count < settings.MaxCandidatesPerRun && queues.Count > 0)
        {
            for (int i = 0; i < queues.Count && selected.Count < settings.MaxCandidatesPerRun; )
            {
                selected.Add(queues[i].Dequeue());
                if (queues[i].Count == 0)
                    queues.RemoveAt(i);
                else
                    i++;
            }
        }

        return (selected, totalUsable);
    }

    /// <summary>Превращает двухбуквенный ISO-код страны (<c>"DE"</c>) в флаг-эмодзи (<c>"🇩🇪"</c>).</summary>
    public static string CountryFlag(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Length != 2)
            return "🌐";

        char a = char.ToUpperInvariant(countryCode[0]);
        char b = char.ToUpperInvariant(countryCode[1]);
        if (a is < 'A' or > 'Z' || b is < 'A' or > 'Z')
            return "🌐";

        return char.ConvertFromUtf32(0x1F1E6 + (a - 'A')) + char.ConvertFromUtf32(0x1F1E6 + (b - 'A'));
    }

    /// <summary>Форматирует читаемое имя сервера с флагом страны, протоколом, пингом и скоростью.</summary>
    public static string FormatNodeTag(ModProxyProbeItemResult item)
    {
        var flag = CountryFlag(item.CountryCode);
        var countryPart = string.IsNullOrWhiteSpace(item.CountryCode)
            ? flag
            : $"{flag} {item.CountryCode.ToUpperInvariant()}";

        var proto = item.Candidate.Protocol.ToLowerInvariant() switch
        {
            "vless" => "VLESS",
            "vmess" => "VMess",
            "trojan" => "Trojan",
            "shadowsocks" => "SS",
            "hysteria2" => "Hy2",
            "hysteria" => "Hysteria",
            "tuic" => "TUIC",
            "anytls" => "AnyTLS",
            "wireguard" => "WG",
            var other => other.ToUpperInvariant(),
        };

        var parts = new List<string>(4) { countryPart, proto };
        if (item.LatencyMs is { } ms)
            parts.Add($"{ms} мс");
        if (item.DownloadMbps is { } mbps)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{mbps:0.#} Мбит/с"));

        return string.Join(" · ", parts);
    }

    private static bool NeedsTlsEncryption(string protocol) =>
        protocol.Equals("vless", StringComparison.OrdinalIgnoreCase)
        || protocol.Equals("vmess", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnencrypted(string? security) =>
        string.IsNullOrWhiteSpace(security)
        || security.Equals("none", StringComparison.OrdinalIgnoreCase);

    private static bool IsRussia(string? code) =>
        string.Equals(code, "RU", StringComparison.OrdinalIgnoreCase);

    private static async Task<(string? Body, string? Error)> FetchSourceAsync(
        string location,
        HttpClient directHttp,
        IWebProxy? tunnelProxy,
        CancellationToken cancellationToken)
    {
        var trimmed = location.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            var direct = await DownloadOnceAsync(directHttp, uri, cancellationToken).ConfigureAwait(false);
            if (direct.Body is not null || tunnelProxy is null || cancellationToken.IsCancellationRequested)
                return direct;

            // Если прямой путь не ответил, пробуем через туннель NetZapret (если поднят).
            using var proxied = new HttpClient(new HttpClientHandler
            {
                Proxy = tunnelProxy,
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.All,
            })
            {
                Timeout = DownloadTimeout,
            };

            var viaTunnel = await DownloadOnceAsync(proxied, uri, cancellationToken).ConfigureAwait(false);
            return viaTunnel.Body is not null ? viaTunnel : direct;
        }

        // Локальный файл на диске.
        try
        {
            if (!File.Exists(trimmed))
                return (null, "файл не найден");

            var info = new FileInfo(trimmed);
            if (info.Length > MaxSourceBytes)
                return (null, "файл больше 5 МБ");

            var text = await File.ReadAllTextAsync(trimmed, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            return (text, null);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "ошибка чтения файла: " + ex.GetType().Name);
        }
    }

    private static async Task<(string? Body, string? Error)> DownloadOnceAsync(
        HttpClient http,
        Uri uri,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "sing-box/1.14.0");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, $"HTTP {(int)resp.StatusCode}");

            if (resp.Content.Headers.ContentLength is > MaxSourceBytes)
                return (null, "ответ больше 5 МБ");

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            int total = 0;

            while (true)
            {
                int read = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;

                total += read;
                if (total > MaxSourceBytes)
                    return (null, "ответ больше 5 МБ");

                ms.Write(buf, 0, read);
            }

            return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "таймаут скачивания");
        }
        catch (HttpRequestException ex)
        {
            return (null, ex.StatusCode is { } code ? $"HTTP {(int)code}" : "источник недоступен");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, ex.GetType().Name);
        }
    }
}
