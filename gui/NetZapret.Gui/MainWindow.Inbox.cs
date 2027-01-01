using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NetZapret.Core;
using NetZapret.Core.Notifications;

namespace NetZapret.Gui;

/// <summary>
/// Панель «Уведомления» (колокольчик) и однократный тост для срочных объявлений
/// и личных ответов разработчика по отправленным отчётам (1.15.0).
/// </summary>
public partial class MainWindow
{
    private NotificationHub _notifications = NotificationHub.Default;
    private NoticeItem? _toastNotice;
    private readonly HashSet<string> _expandedNoticeIds = new(StringComparer.Ordinal);

    /// <summary>Подменяет источник уведомлений в тестах и снимках интерфейса.</summary>
    internal void BindNotificationsForTest(NotificationHub hub)
    {
        _notifications.Changed -= _onNotifications;
        _notifications = hub;
        _notifications.Changed += _onNotifications;

        if (Section.Content is Views.StatusView status)
            status.BindNotificationsForTest(hub);

        ShowUpdateBadge();
        if (InboxLayer.Visibility == Visibility.Visible)
            RefreshInboxView();
    }

    /// <summary>Открывает выдвижную панель «Уведомления».</summary>
    public void OpenInbox()
    {
        if (RailBorder.Visibility != Visibility.Visible)
            return;

        PendingBar.ClosePopover();
        if (PaletteLayer.Visibility == Visibility.Visible)
            ClosePalette();

        if (NoticeToast.Visibility == Visibility.Visible)
        {
            _toastNotice = null;
            NoticeToast.BeginAnimation(OpacityProperty, null);
            NoticeToast.Opacity = 1;
            NoticeToast.Visibility = Visibility.Collapsed;
        }

        InboxBox.Width = Math.Max(340, Math.Min(468, Root.ActualWidth > 0 ? Root.ActualWidth - 32 : 468));
        RefreshInboxView();
        InboxLayer.Visibility = Visibility.Visible;

        InboxSlide.BeginAnimation(TranslateTransform.XProperty, null);
        InboxBox.BeginAnimation(OpacityProperty, null);
        InboxSlide.X = 0;
        InboxBox.Opacity = 1;

        if (Motion.Enabled && IsLoaded)
        {
            var dur = Motion.ScaleDuration(180);
            var slide = new System.Windows.Media.Animation.DoubleAnimation(28, 0, dur)
            {
                EasingFunction = Motion.EaseOut,
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
            };
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur)
            {
                EasingFunction = Motion.EaseOut,
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
            };
            slide.Freeze();
            fade.Freeze();
            InboxSlide.BeginAnimation(TranslateTransform.XProperty, slide);
            InboxBox.BeginAnimation(OpacityProperty, fade);
        }

        // Если давно не проверяли — мягко подгружаем свежее в фоне (не чаще AutoRefreshInterval).
        if (ReferenceEquals(_notifications, NotificationHub.Default))
            _ = NotificationsWatch.RefreshAsync(force: false);
    }

    /// <summary>Закрывает панель «Уведомления».</summary>
    public void CloseInbox()
    {
        InboxSlide.BeginAnimation(TranslateTransform.XProperty, null);
        InboxBox.BeginAnimation(OpacityProperty, null);
        InboxSlide.X = 0;
        InboxBox.Opacity = 1;
        InboxLayer.Visibility = Visibility.Collapsed;
    }

    private void OnInboxClose(object sender, RoutedEventArgs e) => CloseInbox();

    private void OnInboxBackdrop(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == InboxLayer)
            CloseInbox();
    }

    private async void OnInboxRefresh(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(_notifications, NotificationHub.Default))
        {
            RefreshInboxView();
            return;
        }

        InboxRefreshButton.IsEnabled = false;
        InboxFooterStatus.Text = "Проверяю объявления и ответы…";

        try
        {
            await NotificationsWatch.RefreshAsync(force: true);
        }
        catch (Exception)
        {
            // Ошибка уже записана в _notifications.LastError.
        }
        finally
        {
            if (IsLoaded)
            {
                InboxRefreshButton.IsEnabled = true;
                RefreshInboxView();
            }
        }
    }

    private void OnInboxReadAll(object sender, RoutedEventArgs e)
    {
        _notifications.MarkAllRead();
        RefreshInboxView();
        ShowUpdateBadge();
    }

    private void OnInboxFilter(object sender, RoutedEventArgs e) => RefreshInboxView();

    /// <summary>
    /// Однократно показывает всплывающую карточку, если пришло срочное объявление
    /// или личный ответ по отправленному с этого ПК отчёту.
    /// </summary>
    private void OfferNoticeToastOnce()
    {
        if (!IsLoaded || !IsVisible || WindowState == WindowState.Minimized)
            return;

        if (RailBorder.Visibility != Visibility.Visible || InboxLayer.Visibility == Visibility.Visible)
            return;

        if (NoticeToast.Visibility == Visibility.Visible)
            return;

        var pending = _notifications.TakePendingToast();
        if (pending is null)
            return;

        _toastNotice = pending;
        bool urgent = pending.Level == NoticeLevel.Urgent;
        string accentKey = urgent ? "Danger" : "Accent";

        NoticeToastCard.SetResourceReference(Border.BorderBrushProperty, accentKey);
        NoticeToastIcon.SetResourceReference(TextBlock.ForegroundProperty, accentKey);
        NoticeToastIcon.Text = pending.Kind == NoticeKind.ReportReply ? "\uE8BD" : (urgent ? "\uE7BA" : "\uEA8F");
        NoticeToastTitle.Text = pending.Title;
        NoticeToastBody.Text = NoticeMarkdown.ToPlainText(pending.Body);

        NoticeToast.Visibility = Visibility.Visible;
        Motion.Arrive(NoticeToast, dy: 16);
    }

    private void OnNoticeToastClose(object sender, RoutedEventArgs e)
    {
        _toastNotice = null;
        Motion.Leave(NoticeToast, dy: 10);
    }

    private void OnNoticeToastOpen(object sender, RoutedEventArgs e)
    {
        if (_toastNotice?.Kind == NoticeKind.ReportReply)
            InboxFilterReplies.IsChecked = true;
        else
            InboxFilterAll.IsChecked = true;

        _toastNotice = null;
        Motion.Leave(NoticeToast, dy: 10);
        OpenInbox();
    }

    internal void RefreshInboxView()
    {
        var allItems = _notifications.GetItems();
        var activeTickets = _notifications.GetActiveTickets();
        int unread = _notifications.UnreadCount();

        InboxUnreadPill.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        InboxUnreadText.Text = unread.ToString(CultureInfo.InvariantCulture);
        InboxReadAllButton.IsEnabled = unread > 0;
        InboxRefreshButton.IsEnabled = !_notifications.IsRefreshing;

        // Верхняя плашка открытых обращений (если есть тикеты, по которым ждём/получаем ответы).
        InboxTicketsList.Children.Clear();
        if (activeTickets.Count > 0)
        {
            InboxTicketsBanner.Visibility = Visibility.Visible;
            foreach (var ticket in activeTickets)
                InboxTicketsList.Children.Add(BuildTicketChip(ticket));
        }
        else
        {
            InboxTicketsBanner.Visibility = Visibility.Collapsed;
        }

        // Фильтрация по вкладке.
        IEnumerable<NoticeItem> visible = allItems;
        if (InboxFilterNews.IsChecked == true)
            visible = allItems.Where(i => i.Kind == NoticeKind.Announcement);
        else if (InboxFilterReplies.IsChecked == true)
            visible = allItems.Where(i => i.Kind == NoticeKind.ReportReply);

        var activeTicketsById = activeTickets
            .ToDictionary(t => t.TicketId, StringComparer.OrdinalIgnoreCase);

        var filtered = visible.ToList();
        InboxItemsPanel.Children.Clear();

        foreach (var item in filtered)
            InboxItemsPanel.Children.Add(BuildNoticeCard(item, activeTicketsById));

        if (filtered.Count == 0)
        {
            InboxEmpty.Visibility = Visibility.Visible;
            if (InboxFilterReplies.IsChecked == true)
            {
                InboxEmptyTitle.Text = activeTickets.Count > 0
                    ? "Ответов пока нет"
                    : "Обращений с этого ПК пока нет";
                InboxEmptyBody.Text = activeTickets.Count > 0
                    ? "Программа проверяет ответы раз в 4 часа (или по кнопке обновления выше). Как только разработчик ответит, сообщение появится здесь."
                    : "Когда вы отправите отчёт через «Диагностика → Собрать отчёт», ответ разработчика придёт прямо сюда.";
            }
            else if (InboxFilterNews.IsChecked == true)
            {
                InboxEmptyTitle.Text = "Объявлений нет";
                InboxEmptyBody.Text = "Сейчас нет актуальных объявлений для вашей версии NetZapret.";
            }
            else
            {
                InboxEmptyTitle.Text = "Пока уведомлений нет";
                InboxEmptyBody.Text = "Здесь появятся важные объявления разработчика и ответы на отправленные вами отчёты.";
            }
        }
        else
        {
            InboxEmpty.Visibility = Visibility.Collapsed;
        }

        InboxFooterStatus.Text = BuildInboxFooterText(activeTickets.Count);
    }

    private UIElement BuildTicketChip(SubmittedTicket ticket)
    {
        var chip = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(10, 4, 6, 4),
            Margin = new Thickness(0, 0, 8, 6),
        };
        chip.SetResourceReference(Border.BackgroundProperty, "Surface");
        chip.SetResourceReference(Border.BorderBrushProperty, "Border");

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var idText = new TextBlock
        {
            Text = ticket.TicketId,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        idText.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        row.Children.Add(idText);

        var replyBtn = new Button
        {
            Content = "Ответить",
            FontSize = 11.5,
            Padding = new Thickness(8, 2, 8, 2),
            MinWidth = 0,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"Собрать свежий отчёт и отправить его в обращение {ticket.TicketId}",
        };
        replyBtn.SetResourceReference(StyleProperty, "Ghost");
        var capturedTicket = ticket;
        replyBtn.Click += async (_, _) => await ReplyToTicketWithReportAsync(capturedTicket);
        row.Children.Add(replyBtn);

        var closeBtn = new Button
        {
            Content = "\uE711",
            FontSize = 10,
            Padding = new Thickness(6, 2, 6, 2),
            MinWidth = 0,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"Закрыть обращение {ticket.TicketId} и перестать проверять ответы",
        };
        closeBtn.SetResourceReference(StyleProperty, "IconGhost");
        var capturedId = ticket.TicketId;
        closeBtn.Click += (_, _) =>
        {
            _notifications.CloseTicket(capturedId);
            RefreshInboxView();
        };
        row.Children.Add(closeBtn);

        chip.Child = row;
        return chip;
    }

    private UIElement BuildNoticeCard(NoticeItem item, Dictionary<string, SubmittedTicket> activeTicketsById)
    {
        bool fromUser = item.FromUser;
        bool read = fromUser || _notifications.IsRead(item.Id);
        bool isReply = item.Kind == NoticeKind.ReportReply;
        bool isUrgent = !fromUser && item.Level == NoticeLevel.Urgent;

        string accentKey = fromUser
            ? "Muted"
            : isUrgent
                ? "Danger"
                : item.Level == NoticeLevel.Important && !isReply
                    ? "Warn"
                    : isReply || item.Level == NoticeLevel.Release
                        ? "Accent"
                        : "Muted";

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 10),
        };
        card.SetResourceReference(Border.BackgroundProperty, read ? "Surface" : "Raised");
        card.SetResourceReference(Border.BorderBrushProperty,
            !read && (isUrgent || isReply || item.Level == NoticeLevel.Important) ? accentKey : "Border");

        if (!read)
        {
            card.Cursor = Cursors.Hand;
            card.MouseLeftButtonUp += (_, e) =>
            {
                if (e.OriginalSource is ContentElement
                    || (e.OriginalSource is DependencyObject dep && FindAncestor<Button>(dep) is not null))
                {
                    return;
                }

                _notifications.MarkRead(item.Id);
                RefreshInboxView();
                ShowUpdateBadge();
            };
        }

        var stack = new StackPanel();

        // Верхняя строка: точка непрочитанного + плашка категории + дата.
        var meta = new Grid();
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (!read)
        {
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            dot.SetResourceReference(Shape.FillProperty, isUrgent ? "Danger" : "Accent");
            leftMeta.Children.Add(dot);
        }

        var badgeText = fromUser
            ? (item.TicketId is not null ? $"Ваш отчёт · {item.TicketId}" : "Ваш отчёт")
            : isReply
                ? (item.TicketId is not null ? $"Ответ по {item.TicketId}" : "Ответ по отчёту")
                : item.Level switch
                {
                    NoticeLevel.Urgent => "Срочно",
                    NoticeLevel.Important => "Важно",
                    NoticeLevel.Release => "Обновление",
                    _ => "Объявление",
                };

        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Surface");
        badge.SetResourceReference(Border.BorderBrushProperty, accentKey == "Muted" ? "Border" : accentKey);

        var badgeLabel = new TextBlock
        {
            Text = badgeText,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
        };
        badgeLabel.SetResourceReference(TextBlock.ForegroundProperty, accentKey);
        badge.Child = badgeLabel;
        leftMeta.Children.Add(badge);

        Grid.SetColumn(leftMeta, 0);
        meta.Children.Add(leftMeta);

        var blocks = NoticeMarkdown.Parse(item.Body);
        var plainBody = NoticeMarkdown.ToPlainText(blocks);

        var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var dateLabel = new TextBlock
        {
            Text = FormatNoticeDate(item.PublishedAt),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        dateLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        rightMeta.Children.Add(dateLabel);

        if (plainBody.Length > 0)
        {
            var copyBtn = new Button
            {
                Content = "\uE8C8",
                FontSize = 11,
                Padding = new Thickness(6, 2, 6, 2),
                MinWidth = 0,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Скопировать текст",
            };
            copyBtn.SetResourceReference(StyleProperty, "IconGhost");
            copyBtn.Click += async (_, _) =>
            {
                TextCopy.Copy(plainBody);
                copyBtn.Content = "\uE73E";
                await Task.Delay(1400);
                if (IsLoaded)
                    copyBtn.Content = "\uE8C8";
            };
            rightMeta.Children.Add(copyBtn);
        }

        Grid.SetColumn(rightMeta, 1);
        meta.Children.Add(rightMeta);

        stack.Children.Add(meta);

        // Заголовок и отформатированный текст сообщения (с «Развернуть / Свернуть» для длинных).
        var titleBlock = new TextBlock
        {
            Text = item.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Opacity = read ? 0.85 : 1.0,
        };
        stack.Children.Add(titleBlock);

        bool collapsible = NoticeMarkdown.NeedsCollapse(blocks);
        bool expanded = !collapsible || _expandedNoticeIds.Contains(item.Id);
        var shownBlocks = expanded ? blocks : NoticeMarkdown.BuildPreview(blocks, maxLines: 3);

        var bodyPanel = BuildFormattedNoticeBody(shownBlocks, read);
        bodyPanel.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(bodyPanel);

        if (collapsible)
        {
            // Плоская кликабельная ссылка вместо лишней кнопки с рамкой.
            var toggleText = new TextBlock
            {
                Text = expanded ? "Свернуть ▴" : "Развернуть ▾",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Cursor = Cursors.Hand,
                Tag = expanded ? "collapse" : "expand",
            };
            toggleText.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            var capturedId = item.Id;
            toggleText.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (!_expandedNoticeIds.Add(capturedId))
                    _expandedNoticeIds.Remove(capturedId);
                else if (!read)
                {
                    _notifications.MarkRead(capturedId);
                    ShowUpdateBadge();
                }

                RefreshInboxView();
            };
            stack.Children.Add(toggleText);
        }

        // Нижний ряд действий — строго в одну аккуратную строку:
        // слева главные кнопки (раздел и/или «Ответить»), справа компактные значки (ссылка, прочитано, закрыть).
        var actionsBar = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        actionsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // WrapPanel, а не StackPanel: две подписанные кнопки-ссылки в узкой панели переносятся, а не обрезаются справа.
        var leftActions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        bool hasOpenTicket = !fromUser && isReply && item.TicketId is { } checkTid && activeTicketsById.ContainsKey(checkTid);

        if (!string.IsNullOrWhiteSpace(item.ActionSection))
        {
            var sec = item.ActionSection!;
            var shortLabel = NoticeSafety.ShortSectionLabel(sec);
            var fullLabel = item.ActionLabel ?? NoticeSafety.DefaultSectionLabel(sec);
            var secBtn = new Button
            {
                Content = shortLabel,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = fullLabel,
            };
            ButtonGlyph.SetLead(secBtn, "\uE8A7");
            secBtn.SetResourceReference(StyleProperty, read ? "Ghost" : "Primary");
            secBtn.Click += (_, _) =>
            {
                _notifications.MarkRead(item.Id);
                ShowUpdateBadge();
                CloseInbox();
                NavigateFromNotice(sec);
            };
            leftActions.Children.Add(secBtn);
        }

        if (hasOpenTicket && item.TicketId is { } tid && activeTicketsById.TryGetValue(tid, out var openTicket))
        {
            var replyWithReportBtn = new Button
            {
                Content = "Ответить",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = $"Собрать свежий отчёт и отправить его в обращение {tid}",
            };
            ButtonGlyph.SetLead(replyWithReportBtn, "\uE724");
            replyWithReportBtn.SetResourceReference(StyleProperty, string.IsNullOrWhiteSpace(item.ActionSection) && !read ? "Primary" : "Ghost");
            var capturedTicket = openTicket;
            replyWithReportBtn.Click += async (_, _) =>
            {
                _notifications.MarkRead(item.Id);
                ShowUpdateBadge();
                await ReplyToTicketWithReportAsync(capturedTicket);
            };
            leftActions.Children.Add(replyWithReportBtn);
        }

        if (!string.IsNullOrWhiteSpace(item.Url))
        {
            var linkUrl = item.Url!;
            if (leftActions.Children.Count == 0)
            {
                // У объявления без раздела и тикета единственная кнопка ссылки — с подписью слева.
                var label = !string.IsNullOrWhiteSpace(item.ActionLabel) ? item.ActionLabel! : "Открыть ссылку";
                var linkBtn = new Button
                {
                    Content = label,
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 0, 6, 4),
                    ToolTip = linkUrl,
                };
                ButtonGlyph.SetLead(linkBtn, "\uE8A7");
                linkBtn.SetResourceReference(StyleProperty, "Ghost");
                linkBtn.Click += (_, _) =>
                {
                    _notifications.MarkRead(item.Id);
                    RefreshInboxView();
                    ShowUpdateBadge();
                    ShellOpen.Open(linkUrl, this,
                        ex => InboxFooterStatus.Text = "Не удалось открыть ссылку: " + ex.GetBaseException().Message);
                };
                leftActions.Children.Add(linkBtn);
            }
            else
            {
                // Рядом с разделом/ответом — компактный значок ссылки справа.
                var linkIconBtn = new Button
                {
                    Content = "\uE71B",
                    FontSize = 13,
                    Padding = new Thickness(8, 6, 8, 6),
                    MinWidth = 0,
                    Margin = new Thickness(4, 0, 0, 0),
                    ToolTip = $"Открыть ссылку: {linkUrl}",
                };
                linkIconBtn.SetResourceReference(StyleProperty, "IconGhost");
                linkIconBtn.Click += (_, _) =>
                {
                    _notifications.MarkRead(item.Id);
                    RefreshInboxView();
                    ShowUpdateBadge();
                    ShellOpen.Open(linkUrl, this,
                        ex => InboxFooterStatus.Text = "Не удалось открыть ссылку: " + ex.GetBaseException().Message);
                };
                rightActions.Children.Add(linkIconBtn);
            }
        }

        if (!string.IsNullOrWhiteSpace(item.SecondaryUrl) && !string.IsNullOrWhiteSpace(item.SecondaryLabel))
        {
            var secondaryUrl = item.SecondaryUrl!;
            var secondaryBtn = new Button
            {
                Content = item.SecondaryLabel!,
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 6, 4),
                ToolTip = secondaryUrl,
            };
            secondaryBtn.SetResourceReference(StyleProperty, "Ghost");
            secondaryBtn.Click += (_, _) =>
            {
                _notifications.MarkRead(item.Id);
                RefreshInboxView();
                ShowUpdateBadge();
                ShellOpen.Open(secondaryUrl, this,
                    ex => InboxFooterStatus.Text = "Не удалось открыть ссылку: " + ex.GetBaseException().Message);
            };
            leftActions.Children.Add(secondaryBtn);
        }

        if (!read)
        {
            var readBtn = new Button
            {
                Content = "\uE73E",
                FontSize = 13,
                Padding = new Thickness(8, 6, 8, 6),
                MinWidth = 0,
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = "Отметить прочитанным",
            };
            readBtn.SetResourceReference(StyleProperty, "IconGhost");
            readBtn.Click += (_, _) =>
            {
                _notifications.MarkRead(item.Id);
                RefreshInboxView();
                ShowUpdateBadge();
            };
            rightActions.Children.Add(readBtn);
        }

        if (hasOpenTicket && item.TicketId is { } closeTid)
        {
            var closeTicketBtn = new Button
            {
                Content = "\uE711",
                FontSize = 12,
                Padding = new Thickness(8, 6, 8, 6),
                MinWidth = 0,
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = $"Закрыть обращение {closeTid} (перестать проверять ответы)",
            };
            closeTicketBtn.SetResourceReference(StyleProperty, "IconGhost");
            closeTicketBtn.Click += (_, _) =>
            {
                _notifications.MarkRead(item.Id);
                _notifications.CloseTicket(closeTid);
                RefreshInboxView();
                ShowUpdateBadge();
            };
            rightActions.Children.Add(closeTicketBtn);
        }

        if (leftActions.Children.Count > 0 || rightActions.Children.Count > 0)
        {
            Grid.SetColumn(leftActions, 0);
            Grid.SetColumn(rightActions, 1);
            actionsBar.Children.Add(leftActions);
            actionsBar.Children.Add(rightActions);
            stack.Children.Add(actionsBar);
        }

        card.Child = stack;
        return card;
    }

    /// <summary>
    /// Собирает свежий отчёт и открывает форму отправки в рамках уже открытого обращения
    /// (<c>NZ-XXXXXX</c>), сохраняя прежний номер тикета до его закрытия пользователем.
    /// </summary>
    private async Task ReplyToTicketWithReportAsync(SubmittedTicket ticket)
    {
        if (_problemCollecting)
            return;

        CloseInbox();
        _problemCollecting = true;

        ProblemToastTitle.Text = $"Ответ по обращению {ticket.TicketId}";
        ProblemToastBody.Text = "Собираю свежий отчёт (журналы, диагностику и настройки без ключей и IP)…";
        ProblemToastSend.Content = "Собираю отчёт…";
        ProblemToastSend.IsEnabled = false;
        ProblemToastLater.IsEnabled = false;
        ProblemToastClose.IsEnabled = false;
        ProblemToast.Visibility = Visibility.Visible;
        Motion.Arrive(ProblemToast, dy: 16);

        string outcome;
        try
        {
            outcome = await Views.ReportMaker.MakeAndContinueTicketAsync(this, ticket);
        }
        catch (Exception ex)
        {
            outcome = "Отчёт не собрался: " + ex.GetBaseException().Message;
        }
        finally
        {
            _problemCollecting = false;
        }

        if (!IsLoaded)
            return;

        if (outcome.StartsWith("Отчёт не собрался:", StringComparison.Ordinal))
        {
            ProblemToastBody.Text = outcome;
            ProblemToastSend.Content = "Повторить";
            ProblemToastSend.IsEnabled = true;
            ProblemToastLater.IsEnabled = true;
            ProblemToastClose.IsEnabled = true;
            return;
        }

        _problemNotice = null;
        Motion.Leave(ProblemToast, dy: 10);
        ShowUpdateBadge();
    }

    private void NavigateFromNotice(string section)
    {
        if (string.Equals(section, "update", StringComparison.OrdinalIgnoreCase))
        {
            Open("more");
            return;
        }

        Open(section);
    }

    private string BuildInboxFooterText(int activeTicketsCount)
    {
        if (_notifications.IsRefreshing)
            return "Проверяю объявления и ответы…";

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        if (!settings.CheckNotices && activeTicketsCount == 0)
            return "Проверка объявлений отключена в «Ещё → Обслуживание».";

        var parts = new List<string>();
        if (_notifications.LastCheckedAt is { } last)
        {
            var local = last.ToLocalTime();
            parts.Add($"Проверено в {local:HH:mm}");
        }

        if (!string.IsNullOrWhiteSpace(_notifications.LastSource))
            parts.Add(_notifications.LastSource!);

        if (!string.IsNullOrWhiteSpace(_notifications.LastError))
            parts.Add("сбой сети (показан кэш)");

        if (parts.Count == 0)
            return "Без телеметрии: только статический файл объявлений и открытые вами отчёты.";

        return string.Join(" · ", parts);
    }

    private static string FormatNoticeDate(DateTimeOffset utcOrOffset)
    {
        var local = utcOrOffset.ToLocalTime();
        var today = DateTimeOffset.Now.Date;
        if (local.Date == today)
            return $"Сегодня, {local:HH:mm}";
        if (local.Date == today.AddDays(-1))
            return $"Вчера, {local:HH:mm}";

        return local.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        var node = current;
        while (node is not null)
        {
            if (node is T found)
                return found;
            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }

    /// <summary>
    /// Отрисовывает разобранные блоки <see cref="NoticeMarkdown"/> родными WPF-элементами
    /// без HTML/WebView (с сохранением ClearType и строгим фильтром ссылок).
    /// </summary>
    private StackPanel BuildFormattedNoticeBody(IReadOnlyList<NoticeBlock> blocks, bool read)
    {
        var panel = new StackPanel();
        double textOpacity = read ? 0.8 : 0.95;

        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            double topMargin = i == 0 ? 0 : (block.Kind == NoticeBlockKind.ListItem && blocks[i - 1].Kind == NoticeBlockKind.ListItem ? 3 : 7);

            if (block.Kind == NoticeBlockKind.CodeBlock)
            {
                var codeText = block.Code ?? string.Empty;
                var codeBox = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1.5),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, topMargin, 0, 2),
                };
                codeBox.SetResourceReference(Border.BackgroundProperty, read ? "Backdrop" : "Surface");
                codeBox.SetResourceReference(Border.BorderBrushProperty, "Border");

                var codeGrid = new Grid();
                codeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                codeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var codeBlock = new TextBlock
                {
                    Text = codeText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                codeBlock.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
                codeBlock.SetResourceReference(TextBlock.ForegroundProperty, "Text");
                Grid.SetColumn(codeBlock, 0);
                codeGrid.Children.Add(codeBlock);

                var copyCodeBtn = new Button
                {
                    Content = "\uE8C8",
                    FontSize = 11,
                    Padding = new Thickness(6, 2, 6, 2),
                    MinWidth = 0,
                    Margin = new Thickness(8, -2, -4, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    ToolTip = "Скопировать фрагмент",
                };
                copyCodeBtn.SetResourceReference(StyleProperty, "IconGhost");
                copyCodeBtn.Click += async (_, _) =>
                {
                    TextCopy.Copy(codeText);
                    copyCodeBtn.Content = "\uE73E";
                    await Task.Delay(1400);
                    if (IsLoaded)
                        copyCodeBtn.Content = "\uE8C8";
                };
                Grid.SetColumn(copyCodeBtn, 1);
                codeGrid.Children.Add(copyCodeBtn);

                codeBox.Child = codeGrid;
                panel.Children.Add(codeBox);
                continue;
            }

            var tb = new TextBlock
            {
                FontSize = 12.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Opacity = textOpacity,
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            PopulateNoticeInlines(tb.Inlines, block.Spans);

            if (block.Kind == NoticeBlockKind.ListItem)
            {
                var row = new Grid { Margin = new Thickness(2, topMargin, 0, 0) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 18 });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var marker = new TextBlock
                {
                    Text = block.Marker ?? "•",
                    FontSize = 12.5,
                    LineHeight = 19,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                };
                marker.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                Grid.SetColumn(marker, 0);
                row.Children.Add(marker);

                Grid.SetColumn(tb, 1);
                row.Children.Add(tb);
                panel.Children.Add(row);
            }
            else
            {
                tb.Margin = new Thickness(0, topMargin, 0, 0);
                panel.Children.Add(tb);
            }
        }

        return panel;
    }

    private void PopulateNoticeInlines(InlineCollection inlines, IReadOnlyList<NoticeSpan> spans)
    {
        foreach (var span in spans)
        {
            switch (span.Kind)
            {
                case NoticeSpanKind.Bold:
                    inlines.Add(new Bold(new Run(span.Text)) { FontWeight = FontWeights.SemiBold });
                    break;

                case NoticeSpanKind.Italic:
                {
                    // Без искусственного наклона FontStyle.Italic: у Bahnschrift нет настоящего курсива,
                    // и синтетический скос выглядит неровно. Выделяем ровным приглушённым оттенком.
                    var noteRun = new Run(span.Text);
                    noteRun.SetResourceReference(TextElement.ForegroundProperty, "Muted");
                    inlines.Add(noteRun);
                    break;
                }

                case NoticeSpanKind.Code:
                {
                    var codeText = span.Text;
                    var copyLink = new Hyperlink(new Run(codeText))
                    {
                        TextDecorations = null,
                        Cursor = Cursors.Hand,
                        ToolTip = $"Нажмите, чтобы скопировать: {codeText}",
                    };
                    copyLink.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
                    copyLink.SetResourceReference(TextElement.ForegroundProperty, "Accent");
                    copyLink.Click += (_, _) => CopyCodeWithNotice(codeText);
                    inlines.Add(copyLink);
                    break;
                }

                case NoticeSpanKind.Link when span.Url is not null:
                {
                    var linkUrl = span.Url;
                    var link = new Hyperlink(new Run(span.Text))
                    {
                        ToolTip = linkUrl,
                        Cursor = Cursors.Hand,
                    };
                    link.SetResourceReference(TextElement.ForegroundProperty, "Accent");
                    link.Click += (_, _) => ShellOpen.Open(linkUrl, this,
                        ex => InboxFooterStatus.Text = "Не удалось открыть ссылку: " + ex.GetBaseException().Message);
                    inlines.Add(link);
                    break;
                }

                default:
                    inlines.Add(new Run(span.Text));
                    break;
            }
        }
    }

    private int _copyNoticeGen;

    private async void CopyCodeWithNotice(string value)
    {
        TextCopy.Copy(value);
        int gen = ++_copyNoticeGen;
        var preview = value.Length <= 42 ? value : value[..42] + "…";
        InboxFooterStatus.Text = $"Скопировано: {preview}";

        await Task.Delay(2000);
        if (IsLoaded && gen == _copyNoticeGen)
            InboxFooterStatus.Text = BuildInboxFooterText(_notifications.GetActiveTickets().Count);
    }
}
