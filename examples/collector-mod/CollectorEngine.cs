using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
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

/// <summary>
/// Живой проверенный узел в памяти текущего сеанса: кандидат с исходным payload
/// (для добавления в подписку по клику «+ В VPN») и безопасный снимок для UI.
/// </summary>
public sealed record CollectorFoundNode(
    ModProxyCandidate Candidate,
    CollectorAliveItem Item);

/// <summary>Полный результат одного запуска поиска коллектора.</summary>
public sealed record CollectorRunResult
{
    public bool Ok { get; init; }

    public bool Cancelled { get; init; }

    public string Summary { get; init; } = string.Empty;

    public int TotalParsed { get; init; }

    public int TotalUniqueUsable { get; init; }

    public int TotalProbed { get; init; }

    public int TotalAlive { get; init; }

    public int SavedCount { get; init; }

    public int RejectedBySingBoxCount { get; init; }

    public IReadOnlyList<CollectorSourceOutcome> SourceOutcomes { get; init; } = [];

    public IReadOnlyList<CollectorAliveItem> AliveItems { get; init; } = [];

    /// <summary>Проверенные живые узлы с кандидатами (живут в памяти, не сериализуются в settings.json).</summary>
    public IReadOnlyList<CollectorFoundNode> FoundNodes { get; init; } = [];

    public IReadOnlyList<string> UnknownQueryKeys { get; init; } = [];
}

/// <summary>
/// Конвейер коллектора бесплатных конфигураций VPN:
/// скачивание/чтение источников → разбор и дедупликация через <see cref="IModProxyTools"/> →
/// балансировка кандидатов → этап 1 (пинг + страна) → этап 2 (опционально скорость) →
/// переименование по стране → проверка <c>sing-box check</c> → выдача списка для добавления
/// по одному клику «+ В VPN» или пачкой «Добавить все».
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
        CancellationToken cancellationToken = default,
        bool autoSaveToVpn = false,
        Action<IReadOnlyList<CollectorFoundNode>>? onLiveNodes = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(http);

        var runStopwatch = Stopwatch.StartNew();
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

        try
        {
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
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            runStopwatch.Stop();
            return new CollectorRunResult
            {
                Ok = false,
                Cancelled = true,
                Summary = "Поиск остановлен во время чтения источников.",
                TotalParsed = totalParsed,
                SourceOutcomes = outcomes,
                UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            };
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

        // Этап 1: быстрый TCP-предфильтр + пакетный sing-box (пинг, страна, и при VerifyRealTraffic — 256 КБ против ТСПУ 32 КБ).
        int stage1Done = 0;
        int stage1AliveCount = 0;
        int rawAliveCount = 0;
        int tcpClosedCount = 0;
        int tspuFrozenCount = 0;
        bool cancelled = false;
        var liveSync = new object();
        var liveStage1Survivors = new List<ModProxyProbeItemResult>();
        var seenStage1Ids = new HashSet<string>(StringComparer.Ordinal);
        var stage1Options = BuildStage1ProbeOptions(normalized);

        onProgress?.Invoke(new CollectorProgress(
            "probe-stage1",
            $"Проверяю {selected.Count} кандидатов (TCP-предфильтр + пакетный sing-box)…",
            0,
            selected.Count,
            0));

        try
        {
            var stage1Results = await tools.ProbeManyAsync(
                selected,
                stage1Options,
                item =>
                {
                    int done = Interlocked.Increment(ref stage1Done);
                    if (item.Alive)
                        Interlocked.Increment(ref rawAliveCount);
                    else if (item.Error?.Contains("TCP-порт", StringComparison.OrdinalIgnoreCase) == true)
                        Interlocked.Increment(ref tcpClosedCount);
                    else if (item.Error?.Contains("32 КБ", StringComparison.OrdinalIgnoreCase) == true)
                        Interlocked.Increment(ref tspuFrozenCount);

                    bool passed = item.Alive
                        && item.LatencyMs is { } ms && ms <= normalized.MaxLatencyMs
                        && (!normalized.ExcludeRussia || !IsRussia(item.CountryCode));

                    int aliveNow;
                    List<CollectorFoundNode>? liveSnapshot = null;
                    if (passed)
                    {
                        aliveNow = Interlocked.Increment(ref stage1AliveCount);
                        lock (liveSync)
                        {
                            if (seenStage1Ids.Add(item.Candidate.Identity))
                                liveStage1Survivors.Add(item);

                            if (onLiveNodes is not null)
                            {
                                var sorted = liveStage1Survivors
                                    .OrderBy(r => r.LatencyMs ?? int.MaxValue)
                                    .ToList();
                                (_, liveSnapshot) = BuildFoundNodes(sorted, normalized.MaxAliveToKeep);
                            }
                        }
                    }
                    else
                    {
                        aliveNow = Volatile.Read(ref stage1AliveCount);
                    }

                    if (liveSnapshot is not null)
                    {
                        try { onLiveNodes?.Invoke(liveSnapshot); } catch { }
                    }

                    onProgress?.Invoke(new CollectorProgress(
                        "probe-stage1",
                        $"Проверено {done} из {selected.Count}, живых {aliveNow}",
                        done,
                        selected.Count,
                        aliveNow));
                },
                cancellationToken).ConfigureAwait(false);

            // Добираем узлы, если кастомный ProbeManyAsync вернул результаты без коллбека onProgress.
            lock (liveSync)
            {
                foreach (var r in stage1Results)
                {
                    if (r.Alive
                        && r.LatencyMs is { } ms && ms <= normalized.MaxLatencyMs
                        && (!normalized.ExcludeRussia || !IsRussia(r.CountryCode))
                        && seenStage1Ids.Add(r.Candidate.Identity))
                    {
                        liveStage1Survivors.Add(r);
                    }
                }
            }

            if (stage1Done == 0 && stage1Results.Count > 0)
                stage1Done = stage1Results.Count;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
        }

        List<ModProxyProbeItemResult> survivors;
        lock (liveSync)
        {
            survivors = liveStage1Survivors
                .OrderBy(r => r.LatencyMs ?? int.MaxValue)
                .ToList();
        }

        if (survivors.Count == 0)
        {
            runStopwatch.Stop();
            var details = new List<string>();
            if (tcpClosedCount > 0)
                details.Add($"TCP закрыт: {tcpClosedCount}");
            if (tspuFrozenCount > 0)
                details.Add($"обрыв >32 КБ (ТСПУ): {tspuFrozenCount}");
            if (rawAliveCount > 0 && normalized.ExcludeRussia)
                details.Add($"отсеяны по RU/пингу: {rawAliveCount}");
            var hint = details.Count > 0 ? $" ({string.Join(", ", details)})" : string.Empty;

            return new CollectorRunResult
            {
                Ok = false,
                Cancelled = cancelled,
                Summary = cancelled
                    ? $"Поиск остановлен (проверено {stage1Done} из {selected.Count} за {FormatElapsed(runStopwatch.Elapsed)}) — живых серверов найти не успели."
                    : $"Ни один из {selected.Count} кандидатов не прошёл отбор за {FormatElapsed(runStopwatch.Elapsed)}{hint}.",
                TotalParsed = totalParsed,
                TotalUniqueUsable = totalUniqueUsable,
                TotalProbed = cancelled ? stage1Done : selected.Count,
                TotalAlive = 0,
                SourceOutcomes = outcomes,
                UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        }

        // Этап 2 (опционально): дополнительный строгий отсев по скорости скачивания 512 КБ (≥ MinDownloadMbps).
        List<ModProxyProbeItemResult> ranked = survivors;
        if (normalized.MeasureSpeed && !cancelled)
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
            var stage2Sync = new object();
            var liveStage2Fast = new List<ModProxyProbeItemResult>();
            var seenStage2Ids = new HashSet<string>(StringComparer.Ordinal);

            onProgress?.Invoke(new CollectorProgress(
                "probe-stage2",
                $"Этап 2: замер скорости 512 КБ для {stage2Slice.Count} лучших…",
                0,
                stage2Slice.Count,
                0));

            var stage2Options = BuildStage2ProbeOptions(normalized);

            try
            {
                var stage2Results = await tools.ProbeManyAsync(
                    stage2Slice.Select(r => r.Candidate).ToList(),
                    stage2Options,
                    item =>
                    {
                        int done = Interlocked.Increment(ref stage2Done);
                        bool fast = item.Alive && (item.DownloadMbps ?? 0) >= normalized.MinDownloadMbps;
                        int fastNow;
                        List<CollectorFoundNode>? liveSnapshot = null;

                        if (fast)
                        {
                            fastNow = Interlocked.Increment(ref stage2Fast);
                            var enriched = item with
                            {
                                CountryCode = countryByIdentity.GetValueOrDefault(item.Candidate.Identity),
                                LatencyMs = item.LatencyMs ?? latencyByIdentity.GetValueOrDefault(item.Candidate.Identity),
                            };
                            lock (stage2Sync)
                            {
                                if (seenStage2Ids.Add(enriched.Candidate.Identity))
                                    liveStage2Fast.Add(enriched);

                                if (onLiveNodes is not null)
                                {
                                    var sorted = liveStage2Fast
                                        .OrderByDescending(r => r.DownloadMbps ?? 0)
                                        .ThenBy(r => r.LatencyMs ?? int.MaxValue)
                                        .ToList();
                                    (_, liveSnapshot) = BuildFoundNodes(sorted, normalized.MaxAliveToKeep);
                                }
                            }
                        }
                        else
                        {
                            fastNow = Volatile.Read(ref stage2Fast);
                        }

                        if (liveSnapshot is not null)
                        {
                            try { onLiveNodes?.Invoke(liveSnapshot); } catch { }
                        }

                        onProgress?.Invoke(new CollectorProgress(
                            "probe-stage2",
                            $"Этап 2 (скорость): проверено {done} из {stage2Slice.Count}, быстрых {fastNow}",
                            done,
                            stage2Slice.Count,
                            fastNow));
                    },
                    cancellationToken).ConfigureAwait(false);

                lock (stage2Sync)
                {
                    foreach (var r in stage2Results)
                    {
                        if (r.Alive && (r.DownloadMbps ?? 0) >= normalized.MinDownloadMbps
                            && seenStage2Ids.Add(r.Candidate.Identity))
                        {
                            liveStage2Fast.Add(r with
                            {
                                CountryCode = countryByIdentity.GetValueOrDefault(r.Candidate.Identity),
                                LatencyMs = r.LatencyMs ?? latencyByIdentity.GetValueOrDefault(r.Candidate.Identity),
                            });
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }

            List<ModProxyProbeItemResult> fastRanked;
            lock (stage2Sync)
            {
                fastRanked = liveStage2Fast
                    .OrderByDescending(r => r.DownloadMbps ?? 0)
                    .ThenBy(r => r.LatencyMs ?? int.MaxValue)
                    .ToList();
            }

            if (fastRanked.Count > 0)
            {
                ranked = fastRanked;
            }
            else if (!cancelled)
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
            // Если пользователь остановил проверку во время этапа 2 до первого быстрого результата,
            // оставляем уже найденные живые узлы этапа 1, чтобы не терять их.
        }

        // Формируем топ лучших серверов с понятными именами (флаг, страна, протокол, пинг, скорость).
        var (taggedPairs, pendingFound) = BuildFoundNodes(ranked, normalized.MaxAliveToKeep);

        // Проверяем найденные узлы через sing-box check заранее, чтобы каждый сервер
        // в показанном списке гарантированно добавлялся на вкладку «VPN» без поломок.
        // При ручной остановке используем короткий независимый таймаут, чтобы уже найденные
        // серверы не потерялись из-за отменённого cancellationToken.
        onProgress?.Invoke(new CollectorProgress(
            "validate",
            $"Проверяю {taggedPairs.Count} серверов через sing-box check…",
            taggedPairs.Count,
            taggedPairs.Count,
            taggedPairs.Count));

        ModValidatedSubscriptionBody validated;
        List<CollectorFoundNode> validFound;
        try
        {
            using var cancelValCts = cancelled ? new CancellationTokenSource(TimeSpan.FromSeconds(8)) : null;
            var valToken = cancelValCts?.Token ?? cancellationToken;
            validated = await tools.BuildValidatedSubscriptionBodyAsync(taggedPairs, valToken).ConfigureAwait(false);

            if (validated.ValidCount == 0 || string.IsNullOrWhiteSpace(validated.Body))
            {
                return new CollectorRunResult
                {
                    Ok = false,
                    Cancelled = cancelled,
                    Summary = $"Все {taggedPairs.Count} отобранных серверов были отклонены проверкой sing-box check.",
                    TotalParsed = totalParsed,
                    TotalUniqueUsable = totalUniqueUsable,
                    TotalProbed = cancelled ? stage1Done : selected.Count,
                    TotalAlive = ranked.Count,
                    RejectedBySingBoxCount = validated.RejectedCount,
                    SourceOutcomes = outcomes,
                    UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
                };
            }

            // Оставляем только реально прошедшие sing-box check узлы.
            var validIdentities = tools.ParseContent(validated.Body, deduplicate: true)
                .Candidates
                .Select(c => c.Identity)
                .ToHashSet(StringComparer.Ordinal);
            validFound = pendingFound.Where(n => validIdentities.Contains(n.Item.Identity)).ToList();
            if (validFound.Count == 0)
                validFound = pendingFound;
        }
        catch (OperationCanceledException) when (cancelled || cancellationToken.IsCancellationRequested)
        {
            // При остановке прямо во время финального sing-box check всё равно показываем уже найденные узлы
            // (при клике «+ В VPN» каждый сервер ещё раз проверяется sing-box check).
            cancelled = true;
            validated = new ModValidatedSubscriptionBody(string.Empty, pendingFound.Count, 0);
            validFound = pendingFound;
        }

        int savedCount = 0;
        if (autoSaveToVpn && !cancelled)
        {
            var write = await AddManyToVpnAsync(
                tools,
                normalized,
                validFound.Select(n => (n.Candidate, n.Item.Tag)).ToList(),
                cancellationToken).ConfigureAwait(false);

            if (!write.Ok)
            {
                return new CollectorRunResult
                {
                    Ok = false,
                    Summary = "Не удалось сохранить подписку: " + write.Message,
                    TotalParsed = totalParsed,
                    TotalUniqueUsable = totalUniqueUsable,
                    TotalProbed = selected.Count,
                    TotalAlive = validFound.Count,
                    RejectedBySingBoxCount = validated.RejectedCount,
                    SourceOutcomes = outcomes,
                    FoundNodes = validFound,
                    AliveItems = validFound.Select(n => n.Item).ToList(),
                    UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
                };
            }

            savedCount = write.SavedCount;
        }

        runStopwatch.Stop();
        var extraNotes = new List<string>();
        if (tspuFrozenCount > 0)
            extraNotes.Add($"отсеяно ТСПУ 32 КБ: {tspuFrozenCount}");
        if (validated.RejectedCount > 0)
            extraNotes.Add($"sing-box check: -{validated.RejectedCount}");
        var extraText = extraNotes.Count > 0 ? $", {string.Join(", ", extraNotes)}" : string.Empty;
        var elapsedText = FormatElapsed(runStopwatch.Elapsed);
        var probedCount = cancelled ? stage1Done : selected.Count;

        string summary;
        if (cancelled)
        {
            summary = $"Поиск остановлен (проверено {probedCount} из {selected.Count} за {elapsedText}{extraText}): найдено {validFound.Count} живых. Нажмите «+ В VPN» у нужного сервера или «Добавить все».";
        }
        else if (autoSaveToVpn)
        {
            summary = $"Найдено {validFound.Count} живых из {selected.Count} за {elapsedText}{extraText}; в «VPN» сохранено: {savedCount}.";
        }
        else
        {
            summary = $"Найдено {validFound.Count} живых из {selected.Count} за {elapsedText} (всего разобрано {totalParsed}{extraText}). Нажмите «+ В VPN» у нужного сервера или «Добавить все».";
        }

        return new CollectorRunResult
        {
            Ok = true,
            Cancelled = cancelled,
            Summary = summary,
            TotalParsed = totalParsed,
            TotalUniqueUsable = totalUniqueUsable,
            TotalProbed = probedCount,
            TotalAlive = validFound.Count,
            SavedCount = savedCount,
            RejectedBySingBoxCount = validated.RejectedCount,
            SourceOutcomes = outcomes,
            FoundNodes = validFound,
            AliveItems = validFound.Select(n => n.Item).ToList(),
            UnknownQueryKeys = unknownKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    internal static (List<(ModProxyCandidate Candidate, string Tag)> TaggedPairs, List<CollectorFoundNode> Nodes)
        BuildFoundNodes(IEnumerable<ModProxyProbeItemResult> ranked, int limit)
    {
        var chosen = ranked.Take(Math.Max(1, limit)).ToList();
        var usedTags = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var taggedPairs = new List<(ModProxyCandidate Candidate, string Tag)>(chosen.Count);
        var nodes = new List<CollectorFoundNode>(chosen.Count);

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
            nodes.Add(new CollectorFoundNode(
                item.Candidate,
                new CollectorAliveItem
                {
                    Identity = item.Candidate.Identity,
                    Tag = tag,
                    Protocol = item.Candidate.Protocol,
                    Security = item.Candidate.Security,
                    Host = item.Candidate.Host,
                    Port = item.Candidate.Port,
                    CountryCode = item.CountryCode,
                    LatencyMs = item.LatencyMs ?? 0,
                    DownloadMbps = item.DownloadMbps,
                }));
        }

        return (taggedPairs, nodes);
    }

    /// <summary>Добавляет один выбранный сервер в локальную подписку коллектора на вкладке «VPN».</summary>
    public static Task<ModSubscriptionWriteResult> AddOneToVpnAsync(
        IModProxyTools tools,
        CollectorSettings settings,
        ModProxyCandidate candidate,
        string tag,
        CancellationToken cancellationToken = default) =>
        AddManyToVpnAsync(tools, settings, [(candidate, tag)], cancellationToken);

    /// <summary>
    /// Объединяет уже добавленные серверы собственной подписки с новыми (без дублей по Identity),
    /// проверяет через <c>sing-box check</c> и сохраняет на вкладке «VPN».
    /// </summary>
    public static async Task<ModSubscriptionWriteResult> AddManyToVpnAsync(
        IModProxyTools tools,
        CollectorSettings settings,
        IReadOnlyList<(ModProxyCandidate Candidate, string Tag)> additions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(settings);

        var normalized = settings.Normalize();
        var existing = tools.ReadOwnSubscription();
        var merged = new List<(ModProxyCandidate Candidate, string Tag)>(existing.Count + additions.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var ex in existing)
        {
            if (seen.Add(ex.Identity))
                merged.Add((ex, ex.Tag));
        }

        int addedNew = 0;
        foreach (var (candidate, rawTag) in additions)
        {
            if (seen.Add(candidate.Identity))
            {
                var tag = string.IsNullOrWhiteSpace(rawTag) ? candidate.Tag : rawTag.Trim();
                merged.Add((candidate, tag));
                addedNew++;
            }
        }

        if (merged.Count == 0)
            return new ModSubscriptionWriteResult(false, "Нет серверов для добавления.", 0, tools.GetOwnSubscription());

        var validated = await tools.BuildValidatedSubscriptionBodyAsync(merged, cancellationToken).ConfigureAwait(false);
        if (validated.ValidCount == 0 || string.IsNullOrWhiteSpace(validated.Body))
            return new ModSubscriptionWriteResult(false, "Сервер не прошёл проверку sing-box check.", 0, tools.GetOwnSubscription());

        var saved = tools.SaveOwnSubscription(normalized.SubscriptionName, validated.Body, normalized.EnableInVpnPool);
        if (!saved.Ok)
            return saved;

        var msg = addedNew == 0
            ? $"Серверы уже есть на вкладке «VPN» (всего {saved.SavedCount})."
            : addedNew == 1
                ? $"Сервер добавлен на вкладку «VPN» (всего в папке: {saved.SavedCount})."
                : $"Добавлено серверов: {addedNew} (всего в папке на вкладке «VPN»: {saved.SavedCount}).";

        return saved with { Message = msg };
    }

    /// <summary>Убирает один сервер по <paramref name="identity"/> из локальной подписки коллектора.</summary>
    public static async Task<(bool Ok, string Message, int RemainingCount)> RemoveOneFromVpnAsync(
        IModProxyTools tools,
        CollectorSettings settings,
        string identity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(settings);

        var normalized = settings.Normalize();
        var currentSub = tools.GetOwnSubscription();
        var existing = tools.ReadOwnSubscription();
        var remaining = existing
            .Where(c => !string.Equals(c.Identity, identity, StringComparison.Ordinal))
            .Select(c => (c, c.Tag))
            .ToList();

        if (remaining.Count == existing.Count)
            return (false, "Этого сервера уже нет в подписке коллектора.", existing.Count);

        if (remaining.Count == 0)
        {
            tools.RemoveOwnSubscription();
            return (true, "Последний сервер убран — папка коллектора удалена с вкладки «VPN».", 0);
        }

        var validated = await tools.BuildValidatedSubscriptionBodyAsync(remaining, cancellationToken).ConfigureAwait(false);
        if (validated.ValidCount == 0 || string.IsNullOrWhiteSpace(validated.Body))
        {
            tools.RemoveOwnSubscription();
            return (true, "Папка коллектора очищена.", 0);
        }

        var saved = tools.SaveOwnSubscription(
            string.IsNullOrWhiteSpace(currentSub.Name) ? normalized.SubscriptionName : currentSub.Name,
            validated.Body,
            currentSub.Exists ? currentSub.InPool : normalized.EnableInVpnPool);

        return saved.Ok
            ? (true, $"Сервер убран с вкладки «VPN» (осталось: {saved.SavedCount}).", saved.SavedCount)
            : (false, saved.Message, existing.Count);
    }

    /// <summary>
    /// Фильтрует, дедуплицирует по <see cref="ModProxyCandidate.Identity"/>, расставляет внутри
    /// каждого источника приоритет протоколов (VLESS REALITY / Hysteria2 / TUIC / AnyTLS →
    /// VLESS TLS / Trojan → VMess / прочие, чтобы «шапка» из сотен <c>ss://</c> не съедала квоту)
    /// и равномерно распределяет <see cref="CollectorSettings.MaxCandidatesPerRun"/> между источниками.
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
            var tier0 = new List<ModProxyCandidate>();
            var tier1 = new List<ModProxyCandidate>();
            var tier2 = new List<ModProxyCandidate>();

            foreach (var c in list)
            {
                if (!c.IsUsable)
                    continue;

                if (!allowed.Contains(c.Protocol))
                    continue;

                if (settings.SkipPlainShadowsocks
                    && c.Protocol.Equals("shadowsocks", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (settings.RequireTlsOrReality && NeedsTlsEncryption(c.Protocol) && IsUnencrypted(c.Security))
                    continue;

                if (!seen.Add(c.Identity))
                    continue;

                totalUsable++;
                switch (ProtocolPriorityTier(c))
                {
                    case 0: tier0.Add(c); break;
                    case 1: tier1.Add(c); break;
                    default: tier2.Add(c); break;
                }
            }

            if (tier0.Count + tier1.Count + tier2.Count > 0)
            {
                // Чередуем Tier 0 (VLESS REALITY / Hysteria2 / TUIC / AnyTLS) и Tier 1 (VLESS TLS / Trojan)
                // в пропорции 2:1, чтобы в больших смешанных списках проверялись и REALITY, и TLS-узлы,
                // а голые/вторичные протоколы (Tier 2) всегда шли в самом конце.
                var q = new Queue<ModProxyCandidate>(tier0.Count + tier1.Count + tier2.Count);
                int i0 = 0, i1 = 0;
                while (i0 < tier0.Count || i1 < tier1.Count)
                {
                    for (int k = 0; k < 2 && i0 < tier0.Count; k++)
                        q.Enqueue(tier0[i0++]);
                    if (i1 < tier1.Count)
                        q.Enqueue(tier1[i1++]);
                }

                foreach (var c in tier2)
                    q.Enqueue(c);
                queues.Add(q);
            }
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

    internal static int ProtocolPriorityTier(ModProxyCandidate c)
    {
        if (c.Protocol.Equals("vless", StringComparison.OrdinalIgnoreCase)
            && c.Security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (c.Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase)
            || c.Protocol.Equals("tuic", StringComparison.OrdinalIgnoreCase)
            || c.Protocol.Equals("anytls", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (c.Protocol.Equals("vless", StringComparison.OrdinalIgnoreCase)
            || c.Protocol.Equals("trojan", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
    }

    private static ModProxyProbeOptions BuildStage1ProbeOptions(CollectorSettings normalized)
    {
        int reqMs = Math.Clamp(normalized.MaxLatencyMs, 1000, 2500);
        int totalMs = normalized.VerifyRealTraffic
            ? Math.Clamp(reqMs * 2 + 8000, 12_000, 16_000)
            : Math.Clamp(reqMs * 2 + 2000, 4000, 10_000);

        try
        {
            return BuildStage1BatchOptionsCore(normalized, reqMs, totalMs);
        }
        catch (MissingMethodException)
        {
            return new ModProxyProbeOptions
            {
                MaxParallelism = Math.Min(normalized.Parallelism, 12),
                RequestTimeoutMs = reqMs,
                TotalTimeoutMs = totalMs,
                DetectCountry = normalized.DetectCountry,
                MeasureSpeed = normalized.VerifyRealTraffic,
                SpeedTestBytes = 262_144,
            };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModProxyProbeOptions BuildStage1BatchOptionsCore(CollectorSettings normalized, int reqMs, int totalMs) =>
        new()
        {
            MaxParallelism = normalized.Parallelism,
            RequestTimeoutMs = reqMs,
            TotalTimeoutMs = totalMs,
            DetectCountry = normalized.DetectCountry,
            MeasureSpeed = false,
            UseBatchEngine = true,
            TcpPrecheck = true,
            VerifyPayloadBytes = normalized.VerifyRealTraffic ? 262_144 : 0,
        };

    private static ModProxyProbeOptions BuildStage2ProbeOptions(CollectorSettings normalized)
    {
        try
        {
            return BuildStage2BatchOptionsCore(normalized);
        }
        catch (MissingMethodException)
        {
            return new ModProxyProbeOptions
            {
                MaxParallelism = Math.Min(normalized.Parallelism, 6),
                RequestTimeoutMs = 4000,
                TotalTimeoutMs = 14_000,
                DetectCountry = false,
                MeasureSpeed = true,
                SpeedTestBytes = 524_288,
            };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModProxyProbeOptions BuildStage2BatchOptionsCore(CollectorSettings normalized) =>
        new()
        {
            MaxParallelism = Math.Clamp(normalized.Parallelism, 4, 16),
            RequestTimeoutMs = 4000,
            TotalTimeoutMs = 14_000,
            DetectCountry = false,
            MeasureSpeed = true,
            SpeedTestBytes = 524_288,
            UseBatchEngine = true,
            TcpPrecheck = false,
            VerifyPayloadBytes = 0,
        };

    private static string FormatElapsed(TimeSpan elapsed)
    {
        double sec = elapsed.TotalSeconds;
        return sec < 10
            ? string.Create(CultureInfo.InvariantCulture, $"{sec:0.#} с")
            : $"{Math.Max(1, (int)Math.Round(sec))} с";
    }

    private static readonly Dictionary<string, string> CountryNamesRu = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DE"] = "Германия", ["NL"] = "Нидерланды", ["US"] = "США", ["FI"] = "Финляндия",
        ["FR"] = "Франция", ["GB"] = "Великобритания", ["SE"] = "Швеция", ["PL"] = "Польша",
        ["CH"] = "Швейцария", ["AT"] = "Австрия", ["CZ"] = "Чехия", ["LV"] = "Латвия",
        ["LT"] = "Литва", ["EE"] = "Эстония", ["NO"] = "Норвегия", ["DK"] = "Дания",
        ["IE"] = "Ирландия", ["ES"] = "Испания", ["IT"] = "Италия", ["PT"] = "Португалия",
        ["BE"] = "Бельгия", ["LU"] = "Люксембург", ["RO"] = "Румыния", ["BG"] = "Болгария",
        ["HU"] = "Венгрия", ["SK"] = "Словакия", ["TR"] = "Турция", ["KZ"] = "Казахстан",
        ["AM"] = "Армения", ["GE"] = "Грузия", ["MD"] = "Молдова", ["UA"] = "Украина",
        ["BY"] = "Беларусь", ["RU"] = "Россия", ["CA"] = "Канада", ["JP"] = "Япония",
        ["SG"] = "Сингапур", ["HK"] = "Гонконг", ["KR"] = "Южная Корея", ["TW"] = "Тайвань",
        ["IN"] = "Индия", ["AU"] = "Австралия", ["BR"] = "Бразилия", ["AE"] = "ОАЭ",
        ["IL"] = "Израиль", ["CY"] = "Кипр", ["GR"] = "Греция", ["RS"] = "Сербия",
        ["HR"] = "Хорватия", ["SI"] = "Словения", ["IS"] = "Исландия", ["UZ"] = "Узбекистан",
        ["AZ"] = "Азербайджан", ["MX"] = "Мексика", ["AR"] = "Аргентина", ["CL"] = "Чили",
        ["ZA"] = "ЮАР", ["TH"] = "Таиланд", ["VN"] = "Вьетнам", ["ID"] = "Индонезия",
        ["MY"] = "Малайзия", ["PH"] = "Филиппины", ["NZ"] = "Новая Зеландия",
    };

    /// <summary>Превращает двухбуквенный ISO-код страны (<c>"DE"</c>) в пару региональных индикаторов (<c>"🇩🇪"</c>) для тега подписки.</summary>
    public static string CountryFlag(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Length != 2)
            return string.Empty;

        char a = char.ToUpperInvariant(countryCode[0]);
        char b = char.ToUpperInvariant(countryCode[1]);
        if (a is < 'A' or > 'Z' || b is < 'A' or > 'Z')
            return string.Empty;

        return char.ConvertFromUtf32(0x1F1E6 + (a - 'A')) + char.ConvertFromUtf32(0x1F1E6 + (b - 'A'));
    }

    /// <summary>Короткое название страны по ISO-коду (по-русски для частых стран, иначе сам код).</summary>
    public static string CountryDisplayName(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Length != 2)
            return string.Empty;

        var upper = countryCode.ToUpperInvariant();
        return CountryNamesRu.TryGetValue(upper, out var ru) ? ru : upper;
    }

    /// <summary>
    /// Извлекает двухбуквенный код страны из эмодзи-флага в теге (если <paramref name="knownCountryCode"/> не задан)
    /// и возвращает текст без региональных индикаторов и эмодзи-глобуса (Windows их в WPF не рисует).
    /// </summary>
    public static (string? CountryCode, string CleanTitle) SplitCountryAndCleanTitle(string tag, string? knownCountryCode = null)
    {
        string? detected = NormalizeIso2(knownCountryCode);
        var sb = new StringBuilder(tag.Length);

        for (int i = 0; i < tag.Length; )
        {
            if (i + 3 < tag.Length
                && TryReadRegionalIndicator(tag, i, out char first)
                && TryReadRegionalIndicator(tag, i + 2, out char second))
            {
                detected ??= new string([first, second]);
                i += 4;
                continue;
            }

            if (char.IsSurrogatePair(tag, i))
            {
                int cp = char.ConvertToUtf32(tag, i);
                if (cp == 0x1F310 || cp is >= 0x1F1E6 and <= 0x1F1FF)
                {
                    i += 2;
                    continue;
                }

                sb.Append(tag[i]);
                sb.Append(tag[i + 1]);
                i += 2;
                continue;
            }

            sb.Append(tag[i]);
            i++;
        }

        // Убираем двойные пробелы и висячий разделитель в начале строки.
        var clean = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (clean.StartsWith("· ", StringComparison.Ordinal))
            clean = clean[2..].Trim();

        return (detected, clean.Length > 0 ? clean : tag.Trim());
    }

    private static string? NormalizeIso2(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length != 2)
            return null;

        char a = char.ToUpperInvariant(code[0]);
        char b = char.ToUpperInvariant(code[1]);
        return a is >= 'A' and <= 'Z' && b is >= 'A' and <= 'Z' ? new string([a, b]) : null;
    }

    private static bool TryReadRegionalIndicator(string text, int index, out char letter)
    {
        letter = '\0';
        if (index + 1 >= text.Length || !char.IsSurrogatePair(text, index))
            return false;

        int cp = char.ConvertToUtf32(text, index);
        if (cp is < 0x1F1E6 or > 0x1F1FF)
            return false;

        letter = (char)('A' + (cp - 0x1F1E6));
        return true;
    }

    /// <summary>
    /// Форматирует имя сервера для вкладки «VPN»: ведущая пара региональных индикаторов
    /// (<c>CountryTag.Split</c> превращает её в картинку флага в <c>VpnView</c>), затем
    /// русское название страны (или код), протокол, пинг и скорость.
    /// </summary>
    public static string FormatNodeTag(ModProxyProbeItemResult item)
    {
        var flag = CountryFlag(item.CountryCode);
        var countryName = CountryDisplayName(item.CountryCode);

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

        var parts = new List<string>(4);
        if (countryName.Length > 0)
            parts.Add(flag.Length > 0 ? $"{flag} {countryName}" : countryName);
        parts.Add(proto);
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
