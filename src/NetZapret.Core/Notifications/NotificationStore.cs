using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetZapret.Core.Notifications;

/// <summary>Сохранённое состояние ленты уведомлений (<c>runtime\notifications.json</c>).</summary>
public sealed record NotificationsState
{
    public List<NoticeItem> Announcements { get; init; } = [];

    public List<NoticeItem> Replies { get; init; } = [];

    public List<string> ReadIds { get; init; } = [];

    public List<string> ToastedIds { get; init; } = [];

    public DateTimeOffset? LastCheckedAt { get; init; }

    public string? LastSource { get; init; }
}

/// <summary>Сохранённые обращения с секретными токенами (<c>runtime\report-tickets.json</c>).</summary>
public sealed record TicketsState
{
    public List<SubmittedTicket> Tickets { get; init; } = [];
}

/// <summary>
/// Потокобезопасное локальное хранилище ленты уведомлений и токенов обращений.
/// </summary>
/// <remarks>
/// Объявления и отметки «прочитано» лежат в <c>runtime\notifications.json</c>,
/// а токены отправленных отчётов — отдельно в <c>runtime\report-tickets.json</c>.
/// Оба файла вне git и не включаются в <c>netzapret-report-*.zip</c>.
/// </remarks>
public sealed class NotificationStore
{
    public static string DefaultNotificationsPath => Path.Combine("runtime", "notifications.json");
    public static string DefaultTicketsPath => Path.Combine("runtime", "report-tickets.json");

    /// <summary>Сколько дней после отправки опрашиваются ответы по обращению.</summary>
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromDays(30);

    private const int MaxStoredIds = 150;
    private const int MaxStoredTickets = 20;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _sync = new();
    private readonly string _notificationsPath;
    private readonly string _ticketsPath;

    public NotificationStore(string? notificationsPath = null, string? ticketsPath = null)
    {
        _notificationsPath = notificationsPath ?? DefaultNotificationsPath;
        _ticketsPath = ticketsPath ?? DefaultTicketsPath;
    }

    public NotificationsState LoadState()
    {
        lock (_sync)
            return ReadJson<NotificationsState>(_notificationsPath) ?? new NotificationsState();
    }

    public void SaveState(NotificationsState state)
    {
        lock (_sync)
        {
            var trimmed = state with
            {
                Announcements = (state.Announcements ?? []).Take(50).ToList(),
                Replies = (state.Replies ?? []).Take(60).ToList(),
                ReadIds = (state.ReadIds ?? []).Distinct(StringComparer.Ordinal).TakeLast(MaxStoredIds).ToList(),
                ToastedIds = (state.ToastedIds ?? []).Distinct(StringComparer.Ordinal).TakeLast(MaxStoredIds).ToList(),
            };

            WriteJson(_notificationsPath, trimmed);
        }
    }

    public IReadOnlyList<SubmittedTicket> LoadTickets()
    {
        lock (_sync)
            return (ReadJson<TicketsState>(_ticketsPath)?.Tickets ?? []).ToList();
    }

    /// <summary>Возвращает только открытые тикеты не старше <see cref="TicketLifetime"/>.</summary>
    public IReadOnlyList<SubmittedTicket> LoadActiveTickets(DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        return LoadTickets()
            .Where(t => !t.Closed
                && !string.IsNullOrWhiteSpace(t.TicketId)
                && !string.IsNullOrWhiteSpace(t.ReplyToken)
                && current - t.CreatedAt <= TicketLifetime)
            .OrderByDescending(t => t.CreatedAt)
            .Take(10)
            .ToList();
    }

    public void AddTicket(SubmittedTicket ticket)
    {
        var id = NoticeSafety.NormalizeTicketId(ticket.TicketId);
        var token = ticket.ReplyToken?.Trim();
        if (id is null || string.IsNullOrEmpty(token))
            return;

        lock (_sync)
        {
            var existing = ReadJson<TicketsState>(_ticketsPath)?.Tickets ?? [];
            existing.RemoveAll(t => string.Equals(t.TicketId, id, StringComparison.OrdinalIgnoreCase));
            existing.Insert(0, ticket with
            {
                TicketId = id,
                ReplyToken = token,
                Summary = string.IsNullOrWhiteSpace(ticket.Summary) ? null : NoticeSafety.Clamp(ticket.Summary, 100),
            });

            if (existing.Count > MaxStoredTickets)
                existing.RemoveRange(MaxStoredTickets, existing.Count - MaxStoredTickets);

            WriteJson(_ticketsPath, new TicketsState { Tickets = existing });
        }
    }

    public bool CloseTicket(string ticketId)
    {
        var id = NoticeSafety.NormalizeTicketId(ticketId);
        if (id is null)
            return false;

        lock (_sync)
        {
            var existing = ReadJson<TicketsState>(_ticketsPath)?.Tickets ?? [];
            int index = existing.FindIndex(t => string.Equals(t.TicketId, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || existing[index].Closed)
                return false;

            existing[index] = existing[index] with { Closed = true };
            WriteJson(_ticketsPath, new TicketsState { Tickets = existing });
            return true;
        }
    }

    /// <summary>Возвращает все сохранённые секретные токены обращений для вырезки в <c>SupportReport</c>.</summary>
    public static IReadOnlyList<string> CollectSecretTokens(string? ticketsPath = null)
    {
        try
        {
            var state = ReadJson<TicketsState>(ticketsPath ?? DefaultTicketsPath);
            if (state?.Tickets is null || state.Tickets.Count == 0)
                return [];

            return state.Tickets
                .Select(t => t.ReplyToken?.Trim())
                .Where(t => !string.IsNullOrEmpty(t) && t!.Length >= 8)
                .Distinct(StringComparer.Ordinal)
                .Cast<string>()
                .ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var raw = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            return JsonSerializer.Deserialize<T>(raw, JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteJson<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(value, JsonOptions));
    }
}
