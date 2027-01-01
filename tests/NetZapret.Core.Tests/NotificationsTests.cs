using System.IO;
using System.Net;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Notifications;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class NotificationsTests
{
    [Theory]
    [InlineData("https://t.me/netzapret23", "https://t.me/netzapret23")]
    [InlineData("https://github.com/RixyPow/netzapret/releases", "https://github.com/RixyPow/netzapret/releases")]
    [InlineData("http://example.com", null)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("cmd:calc", null)]
    [InlineData("https://user:pass@example.com/secret", null)]
    [InlineData("https://localhost/admin", null)]
    [InlineData("https://127.0.0.1/test", null)]
    [InlineData("https://192.168.1.1/router", null)]
    [InlineData("", null)]
    public void NormalizeHttpsUrl_accepts_only_public_https_without_credentials(string input, string? expected)
    {
        Assert.Equal(expected, NoticeSafety.NormalizeHttpsUrl(input));
    }

    [Theory]
    [InlineData("dns", "dns")]
    [InlineData("#desync", "desync")]
    [InlineData("YOUTUBE", "desync")]
    [InlineData("#discord", "desync")]
    [InlineData("updates", "update")]
    [InlineData("home", "status")]
    [InlineData("mods", "mods")]
    [InlineData("shell:exec", null)]
    [InlineData("unknown_tab", null)]
    public void NormalizeSection_whitelists_known_sections(string input, string? expected)
    {
        Assert.Equal(expected, NoticeSafety.NormalizeSection(input));
    }

    [Theory]
    [InlineData("1.15.0", "1.15.0", null, true)]
    [InlineData("1.15.0", "1.16.0", null, false)]
    [InlineData("1.15.0", null, "1.14.9", false)]
    [InlineData("1.15.0", "1.14.0", "1.15.0", true)]
    [InlineData("1.14.2", "1.14.0", "1.15.0", true)]
    [InlineData("1.16.0", "1.14.0", "1.15.0", false)]
    public void MatchesVersion_respects_min_and_max_bounds(string current, string? min, string? max, bool expected)
    {
        Assert.Equal(expected, NoticeSafety.MatchesVersion(current, min, max));
    }

    [Fact]
    public void Repo_notices_json_is_valid_and_parses_for_1_15_0()
    {
        var path = FindRepoFile(Path.Combine("docs", "notices.json"));
        var json = File.ReadAllText(path, Encoding.UTF8);

        Assert.True(NoticesFeed.TryParse(json, "1.15.0", new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero), out var items, out var error), error);
        Assert.NotEmpty(items);
        Assert.Contains(items, i => i.Id == "2026-12-29-notifications-launch");
    }

    [Fact]
    public void TryParse_filters_expired_mismatched_unsafe_and_duplicate_entries()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        const string json = """
        {
          "format": 1,
          "notices": [
            {
              "id": "valid-urgent",
              "date": "2026-12-29T10:00:00Z",
              "level": "urgent",
              "title": "Важное объявление",
              "body": "Обновитесь до свежей версии.",
              "minVersion": "1.14.0",
              "maxVersion": "1.15.0",
              "section": "#update",
              "url": "https://github.com/RixyPow/netzapret"
            },
            {
              "id": "valid-urgent",
              "title": "Дубликат ID",
              "body": "Должен быть отброшен."
            },
            {
              "id": "expired-one",
              "title": "Просрочено",
              "body": "Не должно попасть.",
              "expiresAt": "2026-12-28T00:00:00Z"
            },
            {
              "id": "future-version",
              "title": "Только для 2.0",
              "body": "Не для 1.15.0",
              "minVersion": "2.0.0"
            },
            {
              "id": "sanitized-fields",
              "title": "Безопасность ссылок",
              "body": "Опасная ссылка и чужой раздел вырезаются, текст остаётся.",
              "section": "evil_cmd",
              "url": "file:///C:/Windows/win.ini"
            }
          ]
        }
        """;

        Assert.True(NoticesFeed.TryParse(json, "1.15.0", now, out var items, out var error), error);
        Assert.Equal(2, items.Count);

        var first = items[0];
        Assert.Equal("valid-urgent", first.Id);
        Assert.Equal(NoticeLevel.Urgent, first.Level);
        Assert.Equal("update", first.ActionSection);
        Assert.Equal("https://github.com/RixyPow/netzapret", first.Url);

        var second = items[1];
        Assert.Equal("sanitized-fields", second.Id);
        Assert.Null(second.ActionSection);
        Assert.Null(second.Url);
    }

    [Fact]
    public void TryParse_reads_secondary_action_and_drops_unsafe_or_unlabeled_one()
    {
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        const string json = """
        {
          "format": 1,
          "notices": [
            {
              "id": "two-buttons",
              "title": "Две кнопки",
              "body": "Текст.",
              "action": { "label": "Читать полный обзор в Telegram", "url": "https://t.me/netzapret23/273" },
              "secondaryAction": { "label": "ClaudeHub", "url": "https://claude-hub.ru/?ref=8g7w6csz" }
            },
            {
              "id": "unsafe-second",
              "title": "Опасная вторая",
              "body": "Текст.",
              "url": "https://t.me/netzapret23",
              "secondaryAction": { "label": "Плохая", "url": "file:///C:/Windows/win.ini" }
            },
            {
              "id": "unlabeled-second",
              "title": "Без подписи",
              "body": "Текст.",
              "secondaryAction": { "url": "https://claude-hub.ru/" }
            }
          ]
        }
        """;

        Assert.True(NoticesFeed.TryParse(json, "1.15.1", now, out var items, out var error), error);
        Assert.Equal(3, items.Count);

        Assert.Equal("https://t.me/netzapret23/273", items[0].Url);
        Assert.Equal("Читать полный обзор в Telegram", items[0].ActionLabel);
        Assert.Equal("ClaudeHub", items[0].SecondaryLabel);
        Assert.Equal("https://claude-hub.ru/?ref=8g7w6csz", items[0].SecondaryUrl);

        Assert.Null(items[1].SecondaryUrl);
        Assert.Null(items[1].SecondaryLabel);
        Assert.Null(items[2].SecondaryUrl);
        Assert.Null(items[2].SecondaryLabel);
    }

    [Fact]
    public void TryParse_rejects_payloads_over_max_bytes()
    {
        var big = "{\"format\":1,\"notices\":[{\"id\":\"big\",\"title\":\"t\",\"body\":\"" + new string('A', NoticesFeed.MaxBytes + 100) + "\"}]}";
        Assert.False(NoticesFeed.TryParse(big, "1.15.0", DateTimeOffset.UtcNow, out _, out var error));
        Assert.Contains("128 КБ", error);
    }

    [Fact]
    public async Task NoticesFeed_FetchAsync_falls_back_across_mirrors_and_then_tunnel()
    {
        var mirrors = new (string Name, string Url)[]
        {
            ("Mirror1", "https://mirror1.example/notices.json"),
            ("Mirror2", "https://mirror2.example/notices.json"),
        };
        const string okPayload = """{"format":1,"notices":[{"id":"m1","title":"Новость","body":"Текст"}]}""";

        // 1. Откат на второе зеркало напрямую.
        var calls1 = new List<(string Url, bool ViaProxy)>();
        var r1 = await NoticesFeed.FetchAsync(
            CancellationToken.None,
            tunnelProxy: new WebProxy("http://127.0.0.1:18080"),
            mirrorsOverride: mirrors,
            currentVersion: "1.15.0",
            fetcherOverride: (url, proxy, _) =>
            {
                calls1.Add((url, proxy is not null));
                return Task.FromResult<string?>(url.Contains("mirror2") ? okPayload : null);
            });

        Assert.True(r1.Ok);
        Assert.False(r1.ViaTunnel);
        Assert.Equal("Mirror2", r1.Source);
        Assert.Equal(2, calls1.Count);
        Assert.All(calls1, c => Assert.False(c.ViaProxy));

        // 2. Все прямые зеркала молчат — переход на туннель.
        var r2 = await NoticesFeed.FetchAsync(
            CancellationToken.None,
            tunnelProxy: new WebProxy("http://127.0.0.1:18080"),
            mirrorsOverride: mirrors,
            currentVersion: "1.15.0",
            fetcherOverride: (url, proxy, _) =>
                Task.FromResult<string?>(proxy is not null && url.Contains("mirror1") ? okPayload : null));

        Assert.True(r2.Ok);
        Assert.True(r2.ViaTunnel);
        Assert.Equal("Mirror1", r2.Source);
        Assert.Single(r2.Items);
    }

    [Fact]
    public async Task RepliesClient_makes_zero_requests_without_active_tickets_and_parses_replies_with_tunnel_fallback()
    {
        int calls = 0;
        var empty = await NotificationRepliesClient.FetchAsync(
            [],
            tunnelProxy: new WebProxy("http://127.0.0.1:18080"),
            cancellationToken: CancellationToken.None,
            endpointOverride: "https://reports.example/report",
            fetcherOverride: (_, _, _, _) =>
            {
                calls++;
                return Task.FromResult<string?>(null);
            });

        Assert.False(empty.Checked);
        Assert.Empty(empty.Replies);
        Assert.Equal(0, calls);

        Assert.Equal("https://reports.example/replies", NotificationRepliesClient.ResolveEndpoint("https://reports.example/report"));
        Assert.Equal("https://reports.example/replies", NotificationRepliesClient.ResolveEndpoint("https://reports.example/"));

        var ticket = new SubmittedTicket
        {
            TicketId = "NZ-ABC123",
            ReplyToken = "0123456789abcdef0123456789abcdef",
            Summary = "Не работает DNS",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        string? seenToken = null;
        string? seenUrl = null;
        var fetched = await NotificationRepliesClient.FetchAsync(
            [ticket],
            tunnelProxy: new WebProxy("http://127.0.0.1:18080"),
            cancellationToken: CancellationToken.None,
            endpointOverride: "https://reports.example/report",
            fetcherOverride: (url, token, proxy, _) =>
            {
                seenUrl = url;
                seenToken = token;
                if (proxy is null)
                    return Task.FromResult<string?>(null);

                return Task.FromResult<string?>("""
                {
                  "ok": true,
                  "replies": [
                    {
                      "id": "501",
                      "at": "2026-12-29T10:15:00Z",
                      "text": "Включи Split-DNS и проверь снова.",
                      "section": "dns",
                      "url": "https://github.com/RixyPow/netzapret"
                    },
                    {
                      "id": "502",
                      "at": "2026-12-29T10:16:00Z",
                      "text": "Проверка вырезки опасного URL.",
                      "section": "bad_tab",
                      "url": "file:///C:/secret.txt"
                    }
                  ]
                }
                """);
            });

        Assert.True(fetched.Checked);
        Assert.Equal("https://reports.example/replies?id=NZ-ABC123", seenUrl);
        Assert.Equal(ticket.ReplyToken, seenToken);
        Assert.Equal(2, fetched.Replies.Count);
        Assert.Equal(NoticeKind.ReportReply, fetched.Replies[0].Kind);
        Assert.Equal("dns", fetched.Replies[0].ActionSection);
        Assert.Equal("https://github.com/RixyPow/netzapret", fetched.Replies[0].Url);
        Assert.Equal("NZ-ABC123", fetched.Replies[0].TicketId);
        Assert.Null(fetched.Replies[1].ActionSection);
        Assert.Null(fetched.Replies[1].Url);
    }

    [Fact]
    public async Task NotificationHub_merges_persists_toasts_once_and_respects_CheckNotices_toggle()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-notices-hub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new NotificationStore(
                Path.Combine(dir, "notifications.json"),
                Path.Combine(dir, "report-tickets.json"));
            var hub = new NotificationHub(store);
            var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

            hub.RegisterTicket("NZ-11AA22", "abcdef0123456789abcdef0123456789", "Проблема с YouTube", now.AddHours(-1));
            // Старый тикет старше 30 дней не должен опрашиваться.
            hub.RegisterTicket("NZ-000001", "99999999999999999999999999999999", "Очень старый", now.AddDays(-35));

            var active = hub.GetActiveTickets(now);
            Assert.Single(active);
            Assert.Equal("NZ-11AA22", active[0].TicketId);

            // При CheckNotices = false объявления не качаются, но ответы по открытому тикету проверяются.
            int feedCalls = 0;
            int replyCalls = 0;
            bool okOff = await hub.RefreshAsync(
                AppSettings.Fresh with { CheckNotices = false },
                force: true,
                currentVersion: "1.15.0",
                now: now,
                feedFetcher: (_, _, _) => { feedCalls++; return Task.FromResult<string?>(null); },
                repliesFetcher: (_, _, _, _) =>
                {
                    replyCalls++;
                    return Task.FromResult<string?>("""{"ok":true,"replies":[{"id":"10","at":"2026-12-29T11:30:00Z","text":"Помогла автонастройка?","section":"desync"}]}""");
                });

            Assert.True(okOff);
            Assert.Equal(0, feedCalls);
            Assert.Equal(1, replyCalls);
            Assert.Equal(1, hub.UnreadCount("1.15.0", now));
            Assert.True(hub.HasReplyUnread("1.15.0", now));

            // Тост срабатывает на ответ по отчёту ровно один раз.
            var toast1 = hub.TakePendingToast("1.15.0", now);
            Assert.NotNull(toast1);
            Assert.Equal(NoticeKind.ReportReply, toast1!.Kind);
            Assert.Null(hub.TakePendingToast("1.15.0", now));

            // Теперь включаем CheckNotices и загружаем Info + Urgent объявления.
            const string feedJson = """
            {
              "format": 1,
              "notices": [
                {"id": "info-1", "date": "2026-12-29T11:00:00Z", "level": "info", "title": "Обычная новость", "body": "Без тоста"},
                {"id": "urgent-1", "date": "2026-12-29T11:50:00Z", "level": "urgent", "title": "Срочное", "body": "С тостом"}
              ]
            }
            """;

            await hub.RefreshAsync(
                AppSettings.Fresh with { CheckNotices = true },
                force: true,
                currentVersion: "1.15.0",
                now: now.AddMinutes(5),
                feedFetcher: (_, _, _) => Task.FromResult<string?>(feedJson),
                repliesFetcher: (_, _, _, _) => Task.FromResult<string?>("""{"ok":true,"replies":[{"id":"10","at":"2026-12-29T11:30:00Z","text":"Помогла автонастройка?","section":"desync"}]}"""));

            Assert.Equal(3, hub.UnreadCount("1.15.0", now.AddMinutes(5)));
            Assert.True(hub.HasUrgentUnread("1.15.0", now.AddMinutes(5)));

            var toast2 = hub.TakePendingToast("1.15.0", now.AddMinutes(5));
            Assert.NotNull(toast2);
            Assert.Equal("urgent-1", toast2!.Id);

            // Info-новость тост не поднимает.
            Assert.Null(hub.TakePendingToast("1.15.0", now.AddMinutes(5)));

            // MarkAllRead и CloseTicket сохраняются на диске.
            hub.MarkAllRead("1.15.0", now.AddMinutes(5));
            hub.CloseTicket("NZ-11AA22");

            var reloaded = new NotificationHub(store);
            Assert.Equal(0, reloaded.UnreadCount("1.15.0", now.AddMinutes(5)));
            Assert.Empty(reloaded.GetActiveTickets(now.AddMinutes(5)));
            // История ответов остаётся в ленте даже после закрытия тикета.
            Assert.Contains(reloaded.GetItems("1.15.0", now.AddMinutes(5)), i => i.Kind == NoticeKind.ReportReply && i.TicketId == "NZ-11AA22");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SupportReport_collects_and_scrubs_saved_ticket_reply_tokens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-notices-redact-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var token = "9f8e7d6c5b4a39281716151413121110";
            var store = new NotificationStore(
                Path.Combine(dir, "runtime", "notifications.json"),
                Path.Combine(dir, "runtime", "report-tickets.json"));
            store.AddTicket(new SubmittedTicket
            {
                TicketId = "NZ-FE01DC",
                ReplyToken = token,
                Summary = "Тест секрета",
                CreatedAt = DateTimeOffset.UtcNow,
            });

            var secrets = SupportReport.CollectKnownSecrets(root: dir);
            Assert.Contains(token, secrets);

            var scrubbed = SupportReport.Redact($"X-Ticket-Token: {token}", secrets);
            Assert.DoesNotContain(token, scrubbed);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NotificationHub_RecordUserFollowUp_extends_ticket_never_toasts_and_dedupes_with_worker_replies()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-notices-followup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new NotificationStore(
                Path.Combine(dir, "notifications.json"),
                Path.Combine(dir, "report-tickets.json"));
            var hub = new NotificationHub(store);
            var start = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            var later = start.AddDays(25);

            hub.RegisterTicket("NZ-44BB55", "fedcba9876543210fedcba9876543210", "Начальная проблема", start);
            hub.RecordUserFollowUp("NZ-44BB55", "fedcba9876543210fedcba9876543210", "Свежий отчёт после совета", "u-802", later);

            // Своё продолжение не считается непрочитанным и не поднимает тост.
            Assert.Equal(0, hub.UnreadCount("1.15.0", later));
            Assert.False(hub.HasReplyUnread("1.15.0", later));
            Assert.Null(hub.TakePendingToast("1.15.0", later));

            // Срок тикета продлён — спустя 20 дней после продолжения (45 дней от старта) тикет ещё активен.
            Assert.Single(hub.GetActiveTickets(later.AddDays(20)));

            // Синхронизация с воркером, вернувшим и наш u-802 (from: user), и новый ответ разработчика (from: dev).
            await hub.RefreshAsync(
                AppSettings.Fresh with { CheckNotices = false },
                force: true,
                currentVersion: "1.15.0",
                now: later.AddMinutes(10),
                repliesFetcher: (_, _, _, _) => Task.FromResult<string?>("""
                {
                  "ok": true,
                  "replies": [
                    {"id":"u-802","from":"user","at":"2026-12-26T10:00:00Z","text":"Свежий отчёт после совета"},
                    {"id":"905","from":"dev","at":"2026-12-26T10:05:00Z","text":"По новым логам всё ясно — включи Split-DNS.","section":"dns"}
                  ]
                }
                """));

            var items = hub.GetItems("1.15.0", later.AddMinutes(10));
            Assert.Equal(2, items.Count);
            Assert.Single(items, i => i.FromUser);
            Assert.Single(items, i => !i.FromUser);
            Assert.Equal(1, hub.UnreadCount("1.15.0", later.AddMinutes(10)));
            Assert.True(hub.HasReplyUnread("1.15.0", later.AddMinutes(10)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void NoticeMarkdown_parses_formatting_lists_code_sanitizes_links_and_collapses_long_text()
    {
        const string md = """
        Привет! Посмотрел логи по `*.youtube.com`: **основная причина** — *системный DNS*.

        1. Открой вкладку **DNS** и выбери `Cloudflare (DoH)`.
        - Проверь [инструкцию в вики](https://github.com/RixyPow/netzapret) и [опасную ссылку](javascript:alert(1)).
        - Ещё ссылка: https://t.me/netzapret23.

        ```
        nz dns-mode туннель
        nz restart
        ```

        Если проблема повторится после перезапуска движков, собери свежий отчёт через кнопку ниже и приложи его к этому же обращению — посмотрим новые логи.
        """;

        var blocks = NoticeMarkdown.Parse(md);
        Assert.Contains(blocks, b => b.Kind == NoticeBlockKind.Paragraph);
        Assert.Contains(blocks, b => b.Kind == NoticeBlockKind.ListItem && b.Marker == "1.");
        Assert.Contains(blocks, b => b.Kind == NoticeBlockKind.ListItem && b.Marker == "•");
        Assert.Contains(blocks, b => b.Kind == NoticeBlockKind.CodeBlock && b.Code!.Contains("nz restart"));

        var allSpans = blocks.SelectMany(b => b.Spans).ToList();
        Assert.Contains(allSpans, s => s.Kind == NoticeSpanKind.Code && s.Text == "*.youtube.com");
        Assert.Contains(allSpans, s => s.Kind == NoticeSpanKind.Bold && s.Text == "основная причина");
        Assert.Contains(allSpans, s => s.Kind == NoticeSpanKind.Italic && s.Text == "системный DNS");
        Assert.Contains(allSpans, s => s.Kind == NoticeSpanKind.Link && s.Url == "https://github.com/RixyPow/netzapret");
        Assert.Contains(allSpans, s => s.Kind == NoticeSpanKind.Link && s.Url == "https://t.me/netzapret23");
        // Небезопасная javascript:-ссылка должна стать простым текстом без Url.
        Assert.DoesNotContain(allSpans, s => s.Kind == NoticeSpanKind.Link && (s.Url ?? "").StartsWith("javascript:", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(allSpans, s => s.Kind == NoticeSpanKind.Text && s.Text == "опасную ссылку");

        Assert.True(NoticeMarkdown.NeedsCollapse(blocks));
        var preview = NoticeMarkdown.BuildPreview(blocks, maxLines: 3);
        var previewPlain = NoticeMarkdown.ToPlainText(preview);
        // Построчный отбор берёт целые строки/пункты без обрубков посередине слова и прячет блок кода до разворота.
        Assert.DoesNotContain(preview, b => b.Kind == NoticeBlockKind.CodeBlock);
        Assert.Equal(3, preview.Count);
        Assert.DoesNotContain("**", previewPlain);
        Assert.DoesNotContain("nz restart", previewPlain);
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Не найден файл репозитория: {relative}");
    }
}
