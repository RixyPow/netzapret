using NetZapret.Core;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Журнал автонастройки Discord — для разбора по отчёту: каждый замер, симптомы,
/// пробы рецептов, решения с причинами, записи, «было → стало» и откаты.
/// </summary>
public static class DiscordTuneLog
{
    /// <summary>Файл журнала относительно корня установки.</summary>
    public static string DefaultPath => Path.Combine("runtime", "discord-tune.log");

    private static readonly object Gate = new();

    /// <summary>Замер и решение по нему.</summary>
    public static void Measured(
        AppSettings settings,
        DiscordSymptoms symptoms,
        DiscordProbeReport report,
        DiscordDecision? decision,
        string who)
    {
        var lines = new List<string>
        {
            $"ЗАМЕР ({who}); пресет: {settings.PresetName ?? "не выбран"}; симптомы: {DescribeSymptoms(symptoms)}; стоит: {Describe(settings.Discord)}",
        };
        lines.AddRange(report.Details.Select(l => "  " + l));
        lines.Add("  итог замера: " + report.Totals);

        if (decision is not null)
        {
            lines.Add("  решения:");
            lines.AddRange(decision.Reasons.Select(r => "    " + r));

            if (decision.Tune is { } tune)
                lines.Add($"  предложено: {Describe(tune)}");

            if (decision.ServicePins.Count > 0)
                lines.Add("  пины сервиса: " + string.Join(", ", decision.ServicePins.Select(p => $"{p.SolutionId} ({p.WorkingAddress})")));

            if (decision.RemoveForeignHosts.Count > 0)
                lines.Add($"  снять чужие hosts ({decision.RemoveForeignHosts.Count}): " + string.Join(", ", decision.RemoveForeignHosts.Take(8)));

            if (decision.RuleFixes.Count > 0)
                lines.Add("  правки правил: " + string.Join("; ", decision.RuleFixes.Select(f => $"{f.Kind}:{f.Label}")));

            if (decision.ClearFakeSwaps.Count > 0)
                lines.Add("  сброс подмен секций: " + string.Join(", ", decision.ClearFakeSwaps.Select(s => $"{s.Section} ({s.Blob})")));
        }

        Write(lines);
    }

    /// <summary>Записана настройка (или снята — <c>null</c>).</summary>
    public static void Saved(
        DiscordTune? previous,
        DiscordTune? tune,
        bool restart,
        string who,
        IReadOnlyList<string>? servicePins = null,
        string? cleanupSummary = null) => Write(
    [
        $"ЗАПИСАНО ({who}): было — {Describe(previous)}; стало — {Describe(tune)}"
            + (servicePins is { Count: > 0 } ? $"; пины сервиса: {string.Join(", ", servicePins)}" : string.Empty)
            + (!string.IsNullOrWhiteSpace(cleanupSummary) ? $"; чистка: {cleanupSummary}" : string.Empty)
            + (restart ? "; движки перезапускаются" : "; строка winws2 та же — без перезапуска"),
    ]);

    /// <summary>Перезамер после применения.</summary>
    public static void Compared(DiscordProbeReport after, string said, bool worse, string who)
    {
        var lines = new List<string> { $"ПЕРЕЗАМЕР ({who}): {said}; {(worse ? "хуже — откат" : "не хуже — настройка остаётся")}" };
        lines.AddRange(after.Details.Select(l => "  " + l));
        Write(lines);
    }

    /// <summary>Откат или снятие кнопкой.</summary>
    public static void RolledBack(
        DiscordTune? to,
        string who,
        IReadOnlyList<string>? removedPins = null,
        string? cleanupRollback = null) =>
        Write([$"ОТКАТ ({who}): теперь — {Describe(to)}"
            + (removedPins is { Count: > 0 } ? $"; сняты пины: {string.Join(", ", removedPins)}" : string.Empty)
            + (!string.IsNullOrWhiteSpace(cleanupRollback) ? $"; возвращено: {cleanupRollback}" : string.Empty)]);

    /// <summary>Что-то пошло не так.</summary>
    public static void Failed(string what, string who) => Write([$"СБОЙ ({who}): {what}"]);

    /// <summary>Служебная отметка (синхронизация щита, очистка кэша Discord и т. п.).</summary>
    public static void Note(string what, string who) => Write([$"ЗАМЕТКА ({who}): {what}"]);

    private static string Describe(DiscordTune? tune) => tune switch
    {
        { Active: true } t => Zapret.DiscordAddon.Describe(t) + (t.Measured is { } at ? $" (замер {at:dd.MM HH:mm})" : string.Empty),
        { } => "ничего не меняется",
        null => "не настроено",
    };

    private static string DescribeSymptoms(DiscordSymptoms symptoms)
    {
        if (symptoms == DiscordSymptoms.None)
            return "не отмечены (полная проверка)";

        var parts = new List<string>();
        if (symptoms.HasFlag(DiscordSymptoms.StartupOrUpdates))
            parts.Add("запуск/обновления");
        if (symptoms.HasFlag(DiscordSymptoms.ChatOrGateway))
            parts.Add("чаты/шлюз");
        if (symptoms.HasFlag(DiscordSymptoms.MediaOrImages))
            parts.Add("картинки/медиа");
        if (symptoms.HasFlag(DiscordSymptoms.VoiceConnect))
            parts.Add("подключение к голосу");
        if (symptoms.HasFlag(DiscordSymptoms.VoiceUnstable))
            parts.Add("лаги/обрывы голоса");
        return string.Join(", ", parts);
    }

    private static void Write(IReadOnlyList<string> lines)
    {
        try
        {
            lock (Gate)
            {
                using var log = new RollingLog(DefaultPath, maxBytes: 1024 * 1024, generations: 2);
                var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                log.AppendLine($"{stamp} {lines[0]}");

                foreach (var line in lines.Skip(1))
                    log.AppendLine(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
