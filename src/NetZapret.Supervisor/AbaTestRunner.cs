namespace NetZapret.Supervisor;

/// <summary>Одна сетевая проба хоста внутри фазы A/B/A-теста.</summary>
public sealed record AbaProbeSample(
    string Host,
    bool Opens,
    string Kind,
    string Verdict,
    string? AnsweredIp,
    double? ElapsedMs);

/// <summary>Сводка по YouTube внутри одной фазы A/B/A-теста.</summary>
public sealed record AbaYoutubeSample(
    bool Measured,
    string Summary,
    int TotalNodes,
    int TcpOkCount,
    int QuicOkCount);

/// <summary>Показатели одного хоста за фазу (A1, B или A2).</summary>
public sealed record AbaTargetPhaseSummary(
    string Host,
    string? PinnedIp,
    int Attempts,
    int OpensCount,
    double? MedianMs,
    IReadOnlyList<string> Verdicts,
    IReadOnlyList<string> Kinds);

/// <summary>Результат одной фазы A/B/A-теста.</summary>
public sealed record AbaPhaseSummary(
    string Phase,
    DateTime StartedAtUtc,
    IReadOnlyList<AbaTargetPhaseSummary> Targets,
    AbaYoutubeSample? Youtube);

/// <summary>Итоговый отчёт A/B/A-теста.</summary>
public sealed record AbaRunResult
{
    public bool Ok { get; init; }

    public required string Hypothesis { get; init; }

    public bool RolledBackToA { get; init; }

    /// <summary>Код вердикта: B_BETTER, B_WORSE, NO_DIFFERENCE, UNSTABLE_BASELINE, FAILED.</summary>
    public required string Verdict { get; init; }

    public required string Summary { get; init; }

    public IReadOnlyDictionary<string, string> PinnedIps { get; init; } = new Dictionary<string, string>();

    public AbaPhaseSummary? PhaseA1 { get; init; }

    public AbaPhaseSummary? PhaseB { get; init; }

    public AbaPhaseSummary? PhaseA2 { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Атомарный оркестратор честных A/B/A-тестов:
/// A1 (базовый замер с фиксацией IP) → B (гипотеза + перезапуск) → гарантированный откат к A → A2 (контроль).
/// </summary>
/// <remarks>
/// <para>
/// Фиксация IP из A1 убирает шум смены адресов DNS между фазами (случай <c>fandom.com</c> 10.10,
/// когда разные адреса CDN вели себя противоположно).
/// </para>
/// <para>
/// Контрольная фаза A2 после отката проверяет, что улучшение или ухудшение на B
/// вызвано именно изменением настроек, а не временным сбоем сети или провайдера.
/// </para>
/// </remarks>
public sealed class AbaTestRunner
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Выполняет A/B/A-тест с гарантированным откатом к исходному состоянию A в блоке <c>finally</c>.</summary>
    public async Task<AbaRunResult> RunAsync(
        string hypothesis,
        IReadOnlyList<string> targets,
        int repeats,
        bool pinResolvedIps,
        TimeSpan waitAfterRestart,
        ConfigSnapshotStore snapshots,
        Func<CancellationToken, Task<(bool Ok, string? Error)>> applyVariantBAsync,
        Func<string, CancellationToken, Task<(bool Ok, string Message)>> restartEnginesAsync,
        Func<string, string?, CancellationToken, Task<AbaProbeSample>> probeHostAsync,
        Func<CancellationToken, Task<AbaYoutubeSample?>>? measureYoutubeAsync = null,
        CancellationToken cancellationToken = default)
    {
        repeats = Math.Clamp(repeats, 1, 3);
        var cleanTargets = targets
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

        if (cleanTargets.Count == 0 && measureYoutubeAsync is null)
        {
            return new AbaRunResult
            {
                Ok = false,
                Hypothesis = hypothesis,
                RolledBackToA = true,
                Verdict = "FAILED",
                Summary = "Не заданы ни цели для проверки, ни замер YouTube.",
            };
        }

        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new AbaRunResult
            {
                Ok = false,
                Hypothesis = hypothesis,
                RolledBackToA = true,
                Verdict = "FAILED",
                Summary = "Другой A/B/A-тест уже выполняется — дождитесь его завершения.",
            };
        }

        var warnings = new List<string>();
        var pinnedIps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ConfigSnapshotMeta? snapshotA = null;
        bool variantBApplied = false;
        bool rolledBack = true;

        try
        {
            snapshotA = snapshots.Create($"A/B/A (до «{hypothesis}»)");

            // --- Фаза A1 ---
            var phaseA1 = await MeasurePhaseAsync(
                "A1",
                cleanTargets,
                repeats,
                pinResolvedIps,
                capturePins: pinResolvedIps,
                pinnedIps,
                probeHostAsync,
                measureYoutubeAsync,
                cancellationToken).ConfigureAwait(false);

            // --- Переход к фазе B ---
            variantBApplied = true;
            rolledBack = false;

            var applied = await applyVariantBAsync(cancellationToken).ConfigureAwait(false);
            if (!applied.Ok)
            {
                warnings.Add("Не удалось применить вариант B: " + (applied.Error ?? "неизвестная ошибка"));
                variantBApplied = false;
                rolledBack = await RollbackToAAsync(snapshots, snapshotA, restartEnginesAsync, TimeSpan.Zero, warnings)
                    .ConfigureAwait(false);
                return new AbaRunResult
                {
                    Ok = false,
                    Hypothesis = hypothesis,
                    RolledBackToA = rolledBack,
                    Verdict = "FAILED",
                    Summary = "Вариант B не применён: " + (applied.Error ?? "ошибка"),
                    PinnedIps = pinnedIps,
                    PhaseA1 = phaseA1,
                    Warnings = warnings,
                };
            }

            var restartB = await restartEnginesAsync($"A/B/A фаза B: {hypothesis}", cancellationToken).ConfigureAwait(false);
            if (!restartB.Ok)
                warnings.Add("Перезапуск для фазы B сообщил ошибку: " + restartB.Message);

            if (waitAfterRestart > TimeSpan.Zero)
                await Task.Delay(waitAfterRestart, cancellationToken).ConfigureAwait(false);

            // --- Фаза B ---
            var phaseB = await MeasurePhaseAsync(
                "B",
                cleanTargets,
                repeats,
                pinResolvedIps,
                capturePins: false,
                pinnedIps,
                probeHostAsync,
                measureYoutubeAsync,
                cancellationToken).ConfigureAwait(false);

            // --- Откат к A до фазы A2 (без зависимости от токена отмены вызывающего) ---
            rolledBack = await RollbackToAAsync(snapshots, snapshotA, restartEnginesAsync, waitAfterRestart, warnings)
                .ConfigureAwait(false);
            variantBApplied = false;

            // --- Фаза A2 ---
            var phaseA2 = await MeasurePhaseAsync(
                "A2",
                cleanTargets,
                repeats,
                pinResolvedIps,
                capturePins: false,
                pinnedIps,
                probeHostAsync,
                measureYoutubeAsync,
                cancellationToken).ConfigureAwait(false);

            var (verdict, summary) = Evaluate(phaseA1, phaseB, phaseA2);

            return new AbaRunResult
            {
                Ok = true,
                Hypothesis = hypothesis,
                RolledBackToA = rolledBack,
                Verdict = verdict,
                Summary = summary,
                PinnedIps = pinnedIps,
                PhaseA1 = phaseA1,
                PhaseB = phaseB,
                PhaseA2 = phaseA2,
                Warnings = warnings,
            };
        }
        catch (OperationCanceledException)
        {
            warnings.Add("Тест был отменён; выполняется возврат исходных настроек A.");
            throw;
        }
        finally
        {
            if (variantBApplied && snapshotA is not null)
            {
                rolledBack = await RollbackToAAsync(snapshots, snapshotA, restartEnginesAsync, TimeSpan.Zero, warnings)
                    .ConfigureAwait(false);
            }

            _gate.Release();
        }
    }

    private static async Task<bool> RollbackToAAsync(
        ConfigSnapshotStore snapshots,
        ConfigSnapshotMeta snapshotA,
        Func<string, CancellationToken, Task<(bool Ok, string Message)>> restartEnginesAsync,
        TimeSpan waitAfterRestart,
        List<string> warnings)
    {
        if (!snapshots.TryRestore(snapshotA.Id, out _, out var err))
        {
            warnings.Add("Откат к снимку A не удался: " + err);
            return false;
        }

        try
        {
            using var rollbackCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var restartA = await restartEnginesAsync("A/B/A откат к A", rollbackCts.Token).ConfigureAwait(false);
            if (!restartA.Ok)
                warnings.Add("Перезапуск при откате к A сообщил ошибку: " + restartA.Message);

            if (waitAfterRestart > TimeSpan.Zero)
                await Task.Delay(waitAfterRestart, rollbackCts.Token).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex)
        {
            warnings.Add("Ошибка перезапуска при откате к A: " + LogSecrets.Scrub(ex.GetBaseException().Message));
            return false;
        }
    }

    private static async Task<AbaPhaseSummary> MeasurePhaseAsync(
        string phaseName,
        IReadOnlyList<string> targets,
        int repeats,
        bool usePinnedIps,
        bool capturePins,
        Dictionary<string, string> pinnedIps,
        Func<string, string?, CancellationToken, Task<AbaProbeSample>> probeHostAsync,
        Func<CancellationToken, Task<AbaYoutubeSample?>>? measureYoutubeAsync,
        CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var hostResults = new List<AbaTargetPhaseSummary>(targets.Count);

        foreach (var host in targets)
        {
            string? pinned = usePinnedIps && pinnedIps.TryGetValue(host, out var knownIp) ? knownIp : null;
            int opens = 0;
            var times = new List<double>();
            var verdicts = new List<string>();
            var kinds = new List<string>();

            for (int i = 0; i < repeats; i++)
            {
                var sample = await probeHostAsync(host, pinned, cancellationToken).ConfigureAwait(false);

                if (capturePins && pinned is null && !string.IsNullOrWhiteSpace(sample.AnsweredIp))
                {
                    pinned = sample.AnsweredIp;
                    pinnedIps[host] = pinned;
                }

                if (sample.Opens)
                    opens++;

                if (sample.ElapsedMs is { } ms)
                    times.Add(ms);

                verdicts.Add(sample.Verdict);
                kinds.Add(sample.Kind);
            }

            hostResults.Add(new AbaTargetPhaseSummary(
                host,
                pinned,
                repeats,
                opens,
                Median(times),
                verdicts,
                kinds));
        }

        AbaYoutubeSample? yt = measureYoutubeAsync is not null
            ? await measureYoutubeAsync(cancellationToken).ConfigureAwait(false)
            : null;

        return new AbaPhaseSummary(phaseName, started, hostResults, yt);
    }

    /// <summary>Выносит вердикт по трём фазам A1, B и A2.</summary>
    internal static (string Verdict, string Summary) Evaluate(
        AbaPhaseSummary a1,
        AbaPhaseSummary b,
        AbaPhaseSummary a2)
    {
        int a1Opens = a1.Targets.Sum(t => t.OpensCount);
        int bOpens = b.Targets.Sum(t => t.OpensCount);
        int a2Opens = a2.Targets.Sum(t => t.OpensCount);
        int totalAttempts = a1.Targets.Sum(t => t.Attempts);

        // Если мерили только YouTube — сравниваем по числу ответивших TCP-узлов.
        if (totalAttempts == 0 && a1.Youtube is { Measured: true } y1 && b.Youtube is { Measured: true } yb && a2.Youtube is { Measured: true } y2)
        {
            int drift = Math.Abs(y1.TcpOkCount - y2.TcpOkCount);
            double avgA = (y1.TcpOkCount + y2.TcpOkCount) / 2.0;

            if (drift > Math.Max(2, (int)Math.Ceiling(y1.TotalNodes * 0.2)))
                return ("UNSTABLE_BASELINE", $"Сеть YouTube нестабильна между A1 ({y1.TcpOkCount}/{y1.TotalNodes}) и A2 ({y2.TcpOkCount}/{y2.TotalNodes}); B={yb.TcpOkCount}/{yb.TotalNodes}.");

            if (yb.TcpOkCount >= avgA + 2)
                return ("B_BETTER", $"YouTube TCP лучше на B: A1={y1.TcpOkCount}/{y1.TotalNodes}, B={yb.TcpOkCount}/{yb.TotalNodes}, A2={y2.TcpOkCount}/{y2.TotalNodes}.");

            if (yb.TcpOkCount <= avgA - 2)
                return ("B_WORSE", $"YouTube TCP хуже на B: A1={y1.TcpOkCount}/{y1.TotalNodes}, B={yb.TcpOkCount}/{yb.TotalNodes}, A2={y2.TcpOkCount}/{y2.TotalNodes}.");

            return ("NO_DIFFERENCE", $"Значимой разницы по YouTube нет: A1={y1.TcpOkCount}/{y1.TotalNodes}, B={yb.TcpOkCount}/{yb.TotalNodes}, A2={y2.TcpOkCount}/{y2.TotalNodes}.");
        }

        // Проверка устойчивости базы A1 vs A2: если база сама «плавает» сильнее, чем эффект B, доверять нельзя.
        int baselineDiff = Math.Abs(a1Opens - a2Opens);
        int minA = Math.Min(a1Opens, a2Opens);
        int maxA = Math.Max(a1Opens, a2Opens);

        if (bOpens > maxA && baselineDiff == 0)
            return ("B_BETTER", $"Вариант B улучшил доступность: A1={a1Opens}/{totalAttempts}, B={bOpens}/{totalAttempts}, A2={a2Opens}/{totalAttempts}.");

        if (bOpens < minA && baselineDiff == 0)
            return ("B_WORSE", $"Вариант B ухудшил доступность: A1={a1Opens}/{totalAttempts}, B={bOpens}/{totalAttempts}, A2={a2Opens}/{totalAttempts}.");

        if (bOpens > maxA && (bOpens - maxA) > baselineDiff)
            return ("B_BETTER", $"Вариант B заметно лучше базы (с небольшим дрейфом A1/A2): A1={a1Opens}/{totalAttempts}, B={bOpens}/{totalAttempts}, A2={a2Opens}/{totalAttempts}.");

        if (bOpens < minA && (minA - bOpens) > baselineDiff)
            return ("B_WORSE", $"Вариант B заметно хуже базы (с небольшим дрейфом A1/A2): A1={a1Opens}/{totalAttempts}, B={bOpens}/{totalAttempts}, A2={a2Opens}/{totalAttempts}.");

        if (baselineDiff > 0)
            return ("UNSTABLE_BASELINE", $"База A нестабильна (A1={a1Opens}/{totalAttempts}, A2={a2Opens}/{totalAttempts}, B={bOpens}/{totalAttempts}) — вывод по доступности ненадёжен.");

        // Доступность одинаковая — сравниваем медианную задержку.
        double? msA1 = Median(a1.Targets.Where(t => t.MedianMs.HasValue).Select(t => t.MedianMs!.Value).ToList());
        double? msB = Median(b.Targets.Where(t => t.MedianMs.HasValue).Select(t => t.MedianMs!.Value).ToList());
        double? msA2 = Median(a2.Targets.Where(t => t.MedianMs.HasValue).Select(t => t.MedianMs!.Value).ToList());

        if (msA1.HasValue && msB.HasValue && msA2.HasValue && a1Opens > 0)
        {
            double avgA = (msA1.Value + msA2.Value) / 2.0;
            double diffPct = avgA > 0 ? (avgA - msB.Value) / avgA * 100.0 : 0;

            if (msB.Value < Math.Min(msA1.Value, msA2.Value) && diffPct >= 20)
                return ("B_BETTER", $"Доступность равная ({bOpens}/{totalAttempts}), но B быстрее на {diffPct:0}% (A1={msA1:0} мс, B={msB:0} мс, A2={msA2:0} мс).");

            if (msB.Value > Math.Max(msA1.Value, msA2.Value) && diffPct <= -20)
                return ("B_WORSE", $"Доступность равная ({bOpens}/{totalAttempts}), но B медленнее на {-diffPct:0}% (A1={msA1:0} мс, B={msB:0} мс, A2={msA2:0} мс).");
        }

        return ("NO_DIFFERENCE", $"Разницы не обнаружено: A1={a1Opens}/{totalAttempts}, B={bOpens}/{totalAttempts}, A2={a2Opens}/{totalAttempts}.");
    }

    private static double? Median(List<double> values)
    {
        if (values.Count == 0)
            return null;

        values.Sort();
        int mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2.0;
    }
}
