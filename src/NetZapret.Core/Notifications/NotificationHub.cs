using System.Net;
using NetZapret.Core.Updates;

namespace NetZapret.Core.Notifications;

/// <summary>
/// Единый центр уведомлений NetZapret: объединяет общие объявления разработчика
/// (<see cref="NoticesFeed"/>) и анонимные ответы по отправленным с этого ПК отчётам
/// (<see cref="NotificationRepliesClient"/>), хранит отметки «прочитано» и решает,
/// когда показать однократный тост.
/// </summary>
public sealed class NotificationHub
{
    /// <summary>Общий экземпляр для окна программы.</summary>
    public static NotificationHub Default { get; } = new(new NotificationStore());

    /// <summary>Минимальный интервал между автоматическими фоновыми проверками.</summary>
    public static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromHours(4);

    private readonly NotificationStore _store;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _sync = new();

    private NotificationsState _state = new();
    private List<SubmittedTicket> _activeTickets = [];
    private HashSet<string> _readIds = new(StringComparer.Ordinal);
    private HashSet<string> _toastedIds = new(StringComparer.Ordinal);
    private bool _loaded;
    private bool _refreshing;
    private string? _lastError;

    public NotificationHub(NotificationStore store) => _store = store;

    /// <summary>Лента, число непрочитанных или список обращений изменились.</summary>
    public event Action? Changed;

    public bool IsRefreshing
    {
        get { lock (_sync) return _refreshing; }
    }

    public string? LastError
    {
        get { lock (_sync) return _lastError; }
    }

    public DateTimeOffset? LastCheckedAt
    {
        get { EnsureLoaded(); lock (_sync) return _state.LastCheckedAt; }
    }

    public string? LastSource
    {
        get { EnsureLoaded(); lock (_sync) return _state.LastSource; }
    }

    /// <summary>Читает кэш и список открытых обращений с диска один раз.</summary>
    public void EnsureLoaded(DateTimeOffset? now = null)
    {
        lock (_sync)
        {
            if (_loaded)
                return;

            _state = _store.LoadState();
            _readIds = new HashSet<string>(_state.ReadIds ?? [], StringComparer.Ordinal);
            _toastedIds = new HashSet<string>(_state.ToastedIds ?? [], StringComparer.Ordinal);
            _activeTickets = _store.LoadActiveTickets(now).ToList();
            _loaded = true;
        }
    }

    /// <summary>Актуальная объединённая лента (с фильтрацией по версии и сроку жизни).</summary>
    public IReadOnlyList<NoticeItem> GetItems(string? currentVersion = null, DateTimeOffset? now = null)
    {
        EnsureLoaded(now);
        var ver = currentVersion ?? UpdateCheck.Current;
        var ts = now ?? DateTimeOffset.UtcNow;

        lock (_sync)
        {
            var merged = new List<NoticeItem>(_state.Announcements.Count + _state.Replies.Count);

            foreach (var a in _state.Announcements)
            {
                if (!NoticeSafety.IsExpired(a.ExpiresAt, ts)
                    && NoticeSafety.MatchesVersion(ver, a.MinVersion, a.MaxVersion))
                {
                    merged.Add(a);
                }
            }

            merged.AddRange(_state.Replies);

            return merged
                .OrderByDescending(i => !IsReadItemUnsafe(i) && (i.Kind == NoticeKind.ReportReply || i.Level == NoticeLevel.Urgent))
                .ThenByDescending(i => i.PublishedAt)
                .ToList();
        }
    }

    /// <summary>Открытые обращения с этого ПК (по ним ожидается или уже пришёл ответ).</summary>
    public IReadOnlyList<SubmittedTicket> GetActiveTickets(DateTimeOffset? now = null)
    {
        EnsureLoaded(now);
        lock (_sync) return [.. _activeTickets];
    }

    public bool IsRead(string id)
    {
        EnsureLoaded();
        lock (_sync) return IsReadUnsafe(id);
    }

    private bool IsReadUnsafe(string id) => _readIds.Contains(id);

    private bool IsReadItemUnsafe(NoticeItem item) => item.FromUser || _readIds.Contains(item.Id);

    public int UnreadCount(string? currentVersion = null, DateTimeOffset? now = null)
    {
        var items = GetItems(currentVersion, now);
        lock (_sync) return items.Count(i => !IsReadItemUnsafe(i));
    }

    public bool HasUrgentUnread(string? currentVersion = null, DateTimeOffset? now = null)
    {
        var items = GetItems(currentVersion, now);
        lock (_sync) return items.Any(i => !IsReadItemUnsafe(i) && i.Level == NoticeLevel.Urgent);
    }

    public bool HasReplyUnread(string? currentVersion = null, DateTimeOffset? now = null)
    {
        var items = GetItems(currentVersion, now);
        lock (_sync) return items.Any(i => !IsReadItemUnsafe(i) && i.Kind == NoticeKind.ReportReply && !i.FromUser);
    }

    /// <summary>Помечает одно уведомление прочитанным.</summary>
    public void MarkRead(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        EnsureLoaded();
        bool changed;
        NotificationsState snapshot;

        lock (_sync)
        {
            changed = _readIds.Add(id);
            if (!changed)
                return;

            _state = _state with { ReadIds = _readIds.ToList() };
            snapshot = _state;
        }

        _store.SaveState(snapshot);
        Changed?.Invoke();
    }

    /// <summary>Помечает все текущие уведомления прочитанными.</summary>
    public void MarkAllRead(string? currentVersion = null, DateTimeOffset? now = null)
    {
        var items = GetItems(currentVersion, now);
        if (items.Count == 0)
            return;

        bool changed = false;
        NotificationsState snapshot;

        lock (_sync)
        {
            foreach (var item in items)
            {
                if (!item.FromUser)
                    changed |= _readIds.Add(item.Id);
            }

            if (!changed)
                return;

            _state = _state with { ReadIds = _readIds.ToList() };
            snapshot = _state;
        }

        _store.SaveState(snapshot);
        Changed?.Invoke();
    }

    /// <summary>Регистрирует отправленный отчёт, чтобы программа автоматически проверила ответ по нему.</summary>
    public void RegisterTicket(string ticketId, string replyToken, string? summary = null, DateTimeOffset? createdAt = null)
    {
        EnsureLoaded();
        var ticket = new SubmittedTicket
        {
            TicketId = ticketId,
            ReplyToken = replyToken,
            Summary = summary,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        };
        _store.AddTicket(ticket);

        lock (_sync)
            _activeTickets = _store.LoadActiveTickets().ToList();

        Changed?.Invoke();
    }

    /// <summary>
    /// Фиксирует отправку нового отчёта в рамках уже открытого обращения:
    /// продлевает локальный срок жизни тикета и сразу добавляет запись в историю ленты.
    /// </summary>
    public void RecordUserFollowUp(
        string ticketId,
        string replyToken,
        string description,
        string? followUpId = null,
        DateTimeOffset? at = null)
    {
        EnsureLoaded();
        var normalizedId = NoticeSafety.NormalizeTicketId(ticketId);
        if (normalizedId is null || string.IsNullOrWhiteSpace(replyToken))
            return;

        var when = at ?? DateTimeOffset.UtcNow;
        var cleanBody = NoticeSafety.Clamp(description, NoticeSafety.MaxBodyChars);
        var existingSummary = _activeTickets
            .FirstOrDefault(t => string.Equals(t.TicketId, normalizedId, StringComparison.OrdinalIgnoreCase))
            ?.Summary;

        _store.AddTicket(new SubmittedTicket
        {
            TicketId = normalizedId,
            ReplyToken = replyToken,
            Summary = existingSummary ?? cleanBody,
            CreatedAt = when,
        });

        NotificationsState? snapshot = null;
        lock (_sync)
        {
            _activeTickets = _store.LoadActiveTickets(when).ToList();

            if (cleanBody.Length > 0)
            {
                var rawId = string.IsNullOrWhiteSpace(followUpId)
                    ? $"u-local-{when.ToUnixTimeMilliseconds()}"
                    : NoticeSafety.Clamp(followUpId, 48);
                var noticeId = $"reply:{normalizedId}:{rawId}";

                var entry = new NoticeItem
                {
                    Id = noticeId,
                    Kind = NoticeKind.ReportReply,
                    Level = NoticeLevel.Info,
                    Title = $"Ваш новый отчёт по {normalizedId}",
                    Body = cleanBody,
                    PublishedAt = when,
                    TicketId = normalizedId,
                    FromUser = true,
                };

                var replies = _state.Replies
                    .Where(r => !string.Equals(r.Id, noticeId, StringComparison.Ordinal))
                    .ToList();
                replies.Insert(0, entry);
                _state = _state with { Replies = replies.OrderByDescending(r => r.PublishedAt).ToList() };
                snapshot = _state;
            }
        }

        if (snapshot is not null)
            _store.SaveState(snapshot);

        Changed?.Invoke();
    }

    /// <summary>Закрывает обращение: перестаёт опрашивать воркер по этому номеру.</summary>
    public void CloseTicket(string ticketId)
    {
        EnsureLoaded();
        if (!_store.CloseTicket(ticketId))
            return;

        lock (_sync)
            _activeTickets = _store.LoadActiveTickets().ToList();

        Changed?.Invoke();
    }

    /// <summary>
    /// Возвращает одно самое свежее непрочитанное срочное объявление или личный ответ по отчёту,
    /// которое ещё не показывалось всплывающим тостом, и сразу помечает его показанным.
    /// </summary>
    public NoticeItem? TakePendingToast(string? currentVersion = null, DateTimeOffset? now = null)
    {
        var items = GetItems(currentVersion, now);
        NoticeItem? candidate = null;
        NotificationsState? snapshot = null;

        lock (_sync)
        {
            candidate = items.FirstOrDefault(i =>
                !IsReadItemUnsafe(i)
                && !_toastedIds.Contains(i.Id)
                && ((i.Kind == NoticeKind.ReportReply && !i.FromUser) || i.Level == NoticeLevel.Urgent));

            if (candidate is not null)
            {
                _toastedIds.Add(candidate.Id);
                _state = _state with { ToastedIds = _toastedIds.ToList() };
                snapshot = _state;
            }
        }

        if (snapshot is not null)
            _store.SaveState(snapshot);

        return candidate;
    }

    /// <summary>
    /// Обновляет общие объявления (если включено <see cref="AppSettings.CheckNotices"/>)
    /// и проверяет ответы по открытым обращениям этого ПК.
    /// </summary>
    public async Task<bool> RefreshAsync(
        AppSettings settings,
        Func<IWebProxy?>? tunnelProvider = null,
        bool force = false,
        CancellationToken cancellationToken = default,
        IReadOnlyList<(string Name, string Url)>? mirrorsOverride = null,
        string? repliesEndpointOverride = null,
        string? currentVersion = null,
        DateTimeOffset? now = null,
        Func<string, IWebProxy?, CancellationToken, Task<string?>>? feedFetcher = null,
        Func<string, string, IWebProxy?, CancellationToken, Task<string?>>? repliesFetcher = null)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;
        EnsureLoaded(timestamp);

        var activeTickets = _store.LoadActiveTickets(timestamp);
        bool shouldCheckFeed = settings.CheckNotices;
        bool shouldCheckReplies = activeTickets.Count > 0;

        if (!shouldCheckFeed && !shouldCheckReplies)
            return false;

        if (!force && _state.LastCheckedAt is { } last && timestamp - last < AutoRefreshInterval)
            return false;

        if (!await _refreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return false;

        try
        {
            lock (_sync)
            {
                _refreshing = true;
                _lastError = null;
            }
            Changed?.Invoke();

            var proxy = tunnelProvider?.Invoke();
            NoticesFetchResult? feedResult = null;
            RepliesFetchResult? repliesResult = null;

            if (shouldCheckFeed)
            {
                feedResult = await NoticesFeed.FetchAsync(
                    cancellationToken,
                    tunnelProxy: proxy,
                    mirrorsOverride: mirrorsOverride,
                    currentVersion: currentVersion,
                    now: timestamp,
                    fetcherOverride: feedFetcher).ConfigureAwait(false);
            }

            if (shouldCheckReplies)
            {
                repliesResult = await NotificationRepliesClient.FetchAsync(
                    activeTickets,
                    tunnelProxy: proxy,
                    cancellationToken: cancellationToken,
                    endpointOverride: repliesEndpointOverride,
                    fetcherOverride: repliesFetcher).ConfigureAwait(false);
            }

            NotificationsState snapshot;
            bool anyOk = (feedResult?.Ok == true) || (repliesResult?.Checked == true);

            lock (_sync)
            {
                var nextAnnouncements = feedResult is { Ok: true }
                    ? feedResult.Items.ToList()
                    : _state.Announcements;

                var nextReplies = _state.Replies;
                if (repliesResult is { Checked: true })
                {
                    // Сливаем свежие ответы с уже кэшированными (чтобы ответы по закрытым/старым тикетам не пропадали).
                    var byId = new Dictionary<string, NoticeItem>(StringComparer.Ordinal);
                    foreach (var old in _state.Replies)
                        byId[old.Id] = old;
                    foreach (var fresh in repliesResult.Replies)
                        byId[fresh.Id] = fresh;
                    nextReplies = byId.Values.OrderByDescending(r => r.PublishedAt).ToList();
                }

                _activeTickets = activeTickets.ToList();
                _state = _state with
                {
                    Announcements = nextAnnouncements,
                    Replies = nextReplies,
                    LastCheckedAt = anyOk ? timestamp : _state.LastCheckedAt,
                    LastSource = feedResult is { Ok: true }
                        ? (feedResult.ViaTunnel ? $"{feedResult.Source} (туннель)" : feedResult.Source)
                        : _state.LastSource,
                };
                _lastError = anyOk ? null : (feedResult?.Error ?? repliesResult?.Error);
                snapshot = _state;
            }

            if (anyOk)
                _store.SaveState(snapshot);

            return anyOk;
        }
        finally
        {
            lock (_sync)
                _refreshing = false;

            _refreshGate.Release();
            Changed?.Invoke();
        }
    }
}
