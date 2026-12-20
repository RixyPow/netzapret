using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NetZapret.Core.PendingChanges;

namespace NetZapret.Gui.Views;

/// <summary>
/// Виджет «Неприменённые изменения» внизу левого меню и всплывающий список Popover.
/// </summary>
public partial class PendingChangesBar : UserControl
{
    private const string RestartGlyph = "\uE72C";
    private const string CheckGlyph = "\uE73E";

    private const string RestartWarningToolTip = "Перезапуск оборвёт активные соединения на пару секунд.";

    private static readonly TimeSpan HoverHoldCloseDelay = TimeSpan.FromMilliseconds(300);
    private static readonly Duration EnterDuration = new(TimeSpan.FromMilliseconds(260));
    private static readonly Duration ExitDuration = new(TimeSpan.FromMilliseconds(260));
    private static readonly Duration PopupOpenDuration = new(TimeSpan.FromMilliseconds(200));
    private static readonly Duration PopupCloseDuration = new(TimeSpan.FromMilliseconds(170));

    /// <summary>Задержка, с которой убывающий Popover начинает выталкивать кнопки полосы влево.</summary>
    private static readonly TimeSpan PushOutDelay = TimeSpan.FromMilliseconds(85);

    private PendingChangesService _service = PendingChangesService.Current;
    private readonly DispatcherTimer _hoverCloseTimer;
    private bool _subscribed;
    private bool _compact;
    private bool _hoverHoldActive;
    private bool _pendingHoverHold;
    private bool _exitAnimating;
    private bool _popupClosing;
    private bool _deferredExitForHoverHold;
    private bool _spinning;
    private double _lockedPopupHeight;
    private Window? _popupOwner;

    /// <summary>Поколения анимации ухода: отменённые анимации игнорируют устаревшие Completed.</summary>
    private int _exitAnimGen;

    public PendingChangesBar()
    {
        InitializeComponent();

        _hoverCloseTimer = new DispatcherTimer { Interval = HoverHoldCloseDelay };
        _hoverCloseTimer.Tick += OnHoverCloseTick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Поднимается при изменении видимости полосы — чтобы главное окно показало/скрыло верхний градиент.</summary>
    public event Action<bool>? BarVisibilityChanged;

    /// <summary>Текущее состояние Hover-Hold (для тестов).</summary>
    internal bool IsHoverHoldActive => _hoverHoldActive;

    /// <summary>Боковая панель свёрнута в узкий режим 66 px.</summary>
    internal bool IsCompact => _compact;

    /// <summary>Открыт ли Popover сейчас.</summary>
    public bool IsPopoverOpen => ChangesPopup.IsOpen;

    /// <summary>Привязывает изолированный экземпляр сервиса (используется в модульных тестах GUI).</summary>
    internal void BindService(PendingChangesService service)
    {
        Unsubscribe();
        _service = service;
        if (IsLoaded)
            Subscribe();
        SyncFromService();
    }

    /// <summary>Переключает развёрнутый и свёрнутый (66 px) вид боковой панели.</summary>
    public void SetCompact(bool compact)
    {
        _compact = compact;
        ExpandedPanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CollapsedPanel.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        // Пересчитываем позицию открытого Popover, чтобы он оставался справа от меню.
        if (ChangesPopup.IsOpen)
        {
            var offset = ChangesPopup.HorizontalOffset;
            ChangesPopup.HorizontalOffset = offset + 0.1;
            ChangesPopup.HorizontalOffset = offset;
        }
    }

    /// <summary>Закрывает Popover (например, при открытии палитры Ctrl+K).</summary>
    public void ClosePopover()
    {
        ClosePopoverAnimated(pushOutBar: _deferredExitForHoverHold || _service.Phase == PendingWidgetPhase.Exiting);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Subscribe();
        SyncFromService();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Unsubscribe();
        DetachPopupOwner();
        _hoverCloseTimer.Stop();
        StopSpin();
        ChangesPopup.IsOpen = false;

        // Выгруженное окно не может доиграть анимацию ухода — освобождаем сервис из Exiting.
        if (_exitAnimating || _deferredExitForHoverHold)
        {
            _exitAnimGen++;
            _exitAnimating = false;
            _deferredExitForHoverHold = false;
            ResetVisualTransforms();
            _service.CompleteExit();
        }
    }

    private void Subscribe()
    {
        if (_subscribed)
            return;

        _service.StateChanged += OnServiceStateChanged;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
            return;

        _service.StateChanged -= OnServiceStateChanged;
        _subscribed = false;
    }

    private void OnServiceStateChanged()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (CheckAccess())
            SyncFromService();
        else
            _ = Dispatcher.BeginInvoke(SyncFromService);
    }

    internal void SyncFromService()
    {
        var snap = _service.GetViewSnapshot();
        var phase = snap.Phase;
        var groups = snap.Groups;
        var count = snap.Count;
        var stage = snap.RestartStageText;

        if (_pendingHoverHold && count == 0 && ChangesPopup.IsOpen)
        {
            _pendingHoverHold = false;
            EnterHoverHold();
        }

        string badgeText = count > 99 ? "99+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ExpandedCountText.Text = badgeText;
        ExpandedStatusButton.ToolTip = $"Изменения, ожидающие перезапуск движка ({count})";
        CollapsedCountText.Text = badgeText;
        CollapsedListButton.ToolTip = $"Изменения, ожидающие перезапуск движка ({count})";

        if (!_hoverHoldActive)
        {
            // Заголовок Popover одинаков и в развёрнутом, и в свёрнутом режиме меню.
            PopupHeaderText.Text = $"Изменения ({count})";
            GroupsList.ItemsSource = groups;
            GroupsScroll.Visibility = Visibility.Visible;
            EmptyNoticePanel.Visibility = Visibility.Collapsed;
            PopupCard.MinHeight = 0;
            _lockedPopupHeight = 0;
            FooterWarning.Visibility = Visibility.Visible;
            FooterNoticeText.Visibility = Visibility.Visible;
            FooterDonePanel.Visibility = Visibility.Collapsed;
        }

        bool restarting = phase == PendingWidgetPhase.Restarting;
        bool success = phase == PendingWidgetPhase.Success;

        // Бейдж лежит вне Button ради выноса за край угла: прячем его при нуле/«Применено»,
        // чтобы на выключенной кнопке не висел яркий «0», и приглушаем вместе с кнопкой на перезапуске.
        var badgeVisibility = count > 0 && !success ? Visibility.Visible : Visibility.Collapsed;
        double badgeOpacity = restarting ? 0.55 : 1.0;
        ExpandedBadge.Visibility = badgeVisibility;
        CollapsedBadge.Visibility = badgeVisibility;
        ExpandedBadge.Opacity = badgeOpacity;
        CollapsedBadge.Opacity = badgeOpacity;

        CancelAllButton.Visibility = !_hoverHoldActive && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CancelAllButton.IsEnabled = !restarting;
        GroupsList.IsEnabled = !restarting;

        ExpandedRestartButton.IsEnabled = phase == PendingWidgetPhase.Dirty;
        CollapsedRestartButton.IsEnabled = phase == PendingWidgetPhase.Dirty;
        ExpandedStatusButton.IsEnabled = phase == PendingWidgetPhase.Dirty;
        CollapsedListButton.IsEnabled = phase == PendingWidgetPhase.Dirty;

        if (restarting)
        {
            if (ChangesPopup.IsOpen && !_hoverHoldActive)
                ChangesPopup.IsOpen = false;

            ExpandedRestartIcon.Text = RestartGlyph;
            CollapsedRestartIcon.Text = RestartGlyph;
            ExpandedRestartLabel.Text = string.IsNullOrEmpty(stage) ? "Перезапуск…" : stage;
            ExpandedRestartButton.ToolTip = ExpandedRestartLabel.Text;
            CollapsedRestartButton.ToolTip = ExpandedRestartLabel.Text;
            StartSpin();
        }
        else if (success)
        {
            StopSpin();
            ExpandedRestartIcon.Text = CheckGlyph;
            CollapsedRestartIcon.Text = CheckGlyph;
            ExpandedRestartLabel.Text = "Применено";
            ExpandedRestartButton.ToolTip = "Применено";
            CollapsedRestartButton.ToolTip = "Применено";
            if (ChangesPopup.IsOpen && !_hoverHoldActive)
                ChangesPopup.IsOpen = false;
        }
        else if (phase != PendingWidgetPhase.Exiting)
        {
            StopSpin();
            ExpandedRestartIcon.Text = RestartGlyph;
            CollapsedRestartIcon.Text = RestartGlyph;
            ExpandedRestartLabel.Text = "Перезапустить";
            ExpandedRestartButton.ToolTip = RestartWarningToolTip;
            CollapsedRestartButton.ToolTip = RestartWarningToolTip;
        }

        switch (phase)
        {
            case PendingWidgetPhase.Hidden:
                _exitAnimating = false;
                ResetVisualTransforms();
                BarVisualRoot.Visibility = Visibility.Collapsed;
                // В сценарии Hover-Hold оставляем сам UserControl видимым, пока не закроется Popover.
                Visibility = _hoverHoldActive && ChangesPopup.IsOpen ? Visibility.Visible : Visibility.Collapsed;
                BarVisibilityChanged?.Invoke(false);
                break;

            case PendingWidgetPhase.Exiting:
                // Пока Popover открыт в режиме Hover-Hold, кнопки полосы и Popover уезжают вместе.
                if (_hoverHoldActive && ChangesPopup.IsOpen)
                {
                    _deferredExitForHoverHold = true;
                    break;
                }

                BeginExitAnimation();
                break;

            default:
                bool wasHidden = BarVisualRoot.Visibility != Visibility.Visible;
                if (_exitAnimating || _deferredExitForHoverHold)
                {
                    _exitAnimGen++;
                    _exitAnimating = false;
                    _deferredExitForHoverHold = false;
                    ResetVisualTransforms();
                }

                if (_hoverHoldActive && phase == PendingWidgetPhase.Dirty)
                {
                    _hoverHoldActive = false;
                    _hoverCloseTimer.Stop();
                    PopupHeaderText.Text = $"Изменения ({count})";
                    GroupsList.ItemsSource = groups;
                    GroupsScroll.Visibility = Visibility.Visible;
                    EmptyNoticePanel.Visibility = Visibility.Collapsed;
                    PopupCard.MinHeight = 0;
                    _lockedPopupHeight = 0;
                    FooterWarning.Visibility = Visibility.Visible;
                    FooterNoticeText.Visibility = Visibility.Visible;
                    FooterDonePanel.Visibility = Visibility.Collapsed;
                    CancelAllButton.Visibility = Visibility.Visible;
                }

                Visibility = Visibility.Visible;
                BarVisualRoot.Visibility = Visibility.Visible;
                BarVisibilityChanged?.Invoke(true);

                if (wasHidden && Motion.Enabled && IsLoaded)
                    BeginEnterAnimation();
                else
                    ResetVisualTransforms();

                break;
        }
    }

    /// <summary>Полоса въезжает слева: съезжает по X и проявляется.</summary>
    private void BeginEnterAnimation()
    {
        double offset = _compact ? 66.0 : 236.0;
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation(-offset, 0, EnterDuration) { EasingFunction = easeOut };
        var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(220))) { EasingFunction = easeOut };

        BarSlide.BeginAnimation(TranslateTransform.XProperty, slide);
        BarVisualRoot.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Полоса уезжает влево; beginDelay позволяет Popover «вытолкнуть» её с опозданием.</summary>
    private void BeginExitAnimation(TimeSpan? beginDelay = null)
    {
        if (_exitAnimating)
            return;

        if (!Motion.Enabled || !IsLoaded)
        {
            _deferredExitForHoverHold = false;
            ResetVisualTransforms();
            BarVisualRoot.Visibility = Visibility.Collapsed;
            BarVisibilityChanged?.Invoke(false);
            _service.CompleteExit();
            return;
        }

        int gen = ++_exitAnimGen;
        _exitAnimating = true;
        _deferredExitForHoverHold = false;
        BarVisibilityChanged?.Invoke(false);

        double offset = _compact ? 66.0 : 236.0;
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        var slide = new DoubleAnimation(0, -offset, ExitDuration)
        {
            EasingFunction = easeIn,
            BeginTime = beginDelay ?? TimeSpan.Zero,
        };
        var fade = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(240)))
        {
            EasingFunction = easeIn,
            BeginTime = beginDelay ?? TimeSpan.Zero,
        };

        slide.Completed += (_, _) =>
        {
            // Отменённая анимация не имеет права трогать состояние полосы.
            if (!_exitAnimating || _exitAnimGen != gen)
                return;

            _exitAnimating = false;
            ResetVisualTransforms();
            BarVisualRoot.Visibility = Visibility.Collapsed;
            _service.CompleteExit();
        };

        BarSlide.BeginAnimation(TranslateTransform.XProperty, slide);
        BarVisualRoot.BeginAnimation(OpacityProperty, fade);
    }

    private void ResetVisualTransforms()
    {
        BarSlide.BeginAnimation(TranslateTransform.XProperty, null);
        BarSlide.X = 0;
        BarVisualRoot.BeginAnimation(OpacityProperty, null);
        BarVisualRoot.Opacity = 1;
    }

    private void ResetPopupTransforms()
    {
        PopupSlide.BeginAnimation(TranslateTransform.XProperty, null);
        PopupSlide.X = 0;
        PopupSurface.BeginAnimation(OpacityProperty, null);
        PopupSurface.Opacity = 1;
    }

    private void StartSpin()
    {
        if (_spinning || !Motion.Enabled)
            return;

        _spinning = true;
        var expandedAnim = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(900)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        var collapsedAnim = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(900)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        ExpandedSpin.BeginAnimation(RotateTransform.AngleProperty, expandedAnim);
        CollapsedSpin.BeginAnimation(RotateTransform.AngleProperty, collapsedAnim);
    }

    private void StopSpin()
    {
        if (!_spinning)
            return;

        _spinning = false;
        ExpandedSpin.BeginAnimation(RotateTransform.AngleProperty, null);
        ExpandedSpin.Angle = 0;
        CollapsedSpin.BeginAnimation(RotateTransform.AngleProperty, null);
        CollapsedSpin.Angle = 0;
    }

    private void OnTogglePopover(object sender, RoutedEventArgs e)
    {
        if (ChangesPopup.IsOpen)
        {
            ClosePopoverAnimated(pushOutBar: _deferredExitForHoverHold || _service.Phase == PendingWidgetPhase.Exiting);
            return;
        }

        _popupClosing = false;
        _hoverHoldActive = false;
        _hoverCloseTimer.Stop();
        ResetPopupTransforms();
        SyncFromService();
        if (_service.Phase != PendingWidgetPhase.Dirty)
            return;

        AttachPopupOwner();
        ChangesPopup.IsOpen = true;

        if (!Motion.Enabled || !IsLoaded)
            return;

        // Popover выезжает из кнопки списка: сдвиг по X плюс мягкое проявление.
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation(-20, 0, PopupOpenDuration) { EasingFunction = easeOut };
        var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180))) { EasingFunction = easeOut };

        PopupSlide.BeginAnimation(TranslateTransform.XProperty, slide);
        PopupSurface.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// Задвигает Popover обратно в кнопку; при pushOutBar убывающий Popover выталкивает кнопки полосы влево.
    /// </summary>
    private void ClosePopoverAnimated(bool pushOutBar)
    {
        if (!ChangesPopup.IsOpen)
        {
            if (pushOutBar)
                BeginExitAnimation();

            return;
        }

        if (!Motion.Enabled || !IsLoaded)
        {
            _hoverHoldActive = false;
            PopupCard.MinHeight = 0;
            _lockedPopupHeight = 0;
            ChangesPopup.IsOpen = false;
            ResetPopupTransforms();

            if (pushOutBar)
                BeginExitAnimation();

            return;
        }

        if (_popupClosing)
            return;

        _popupClosing = true;
        _hoverCloseTimer.Stop();

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        var slide = new DoubleAnimation(0, -20, PopupCloseDuration) { EasingFunction = easeIn };
        var fade = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(160))) { EasingFunction = easeIn };

        slide.Completed += (_, _) =>
        {
            if (!_popupClosing)
                return;

            _popupClosing = false;
            _hoverHoldActive = false;
            ChangesPopup.IsOpen = false;
            ResetPopupTransforms();
            PopupCard.MinHeight = 0;
            _lockedPopupHeight = 0;
        };

        PopupSlide.BeginAnimation(TranslateTransform.XProperty, slide);
        PopupSurface.BeginAnimation(OpacityProperty, fade);

        // Убывающий Popover визуально толкает кнопки влево, поэтому уход полосы стартует с задержкой.
        if (pushOutBar)
            BeginExitAnimation(PushOutDelay);
    }

    private async void OnRestartClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _service.RestartAsync();
        }
        catch (Exception)
        {
            // Ошибки пайплайна обрабатываются в RestartAsync; не даём async void уронить окно.
        }
    }

    private async void OnRevertOneClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key })
            return;

        _pendingHoverHold = ChangesPopup.IsOpen && PopupSurface.IsMouseOver;
        if (_service.Count <= 1 && ChangesPopup.IsOpen && PopupCard.ActualHeight > 0)
            _lockedPopupHeight = PopupCard.ActualHeight;
        try
        {
            await _service.RevertChangeAsync(key);
            SyncFromService();
        }
        catch (Exception)
        {
            // Ошибки дискового I/O при откате не должны ронять UI-поток.
        }
        finally
        {
            _pendingHoverHold = false;
        }
    }

    private async void OnRevertAllClick(object sender, RoutedEventArgs e)
    {
        _pendingHoverHold = ChangesPopup.IsOpen && PopupSurface.IsMouseOver;
        if (ChangesPopup.IsOpen && PopupCard.ActualHeight > 0)
            _lockedPopupHeight = PopupCard.ActualHeight;
        try
        {
            await _service.RevertAllAsync();
            SyncFromService();
        }
        catch (Exception)
        {
            // Ошибки дискового I/O при откате не должны ронять UI-поток.
        }
        finally
        {
            _pendingHoverHold = false;
        }
    }

    internal void EnterHoverHold()
    {
        _hoverHoldActive = true;
        _hoverCloseTimer.Stop();

        // Сохраняем высоту Popover, чтобы карточка не «схлопнулась» после отмены изменений.
        if (_lockedPopupHeight > 0)
            PopupCard.MinHeight = PopupCard.ActualHeight > 0
                ? Math.Max(_lockedPopupHeight, PopupCard.ActualHeight)
                : _lockedPopupHeight;

        PopupHeaderText.Text = "Изменения (0)";
        CancelAllButton.Visibility = Visibility.Collapsed;
        GroupsScroll.Visibility = Visibility.Collapsed;
        EmptyNoticePanel.Visibility = Visibility.Visible;
        FooterWarning.Visibility = Visibility.Visible;
        FooterNoticeText.Visibility = Visibility.Collapsed;
        FooterDonePanel.Visibility = Visibility.Visible;
        Visibility = Visibility.Visible;
    }

    private void OnPopupMouseEnter(object sender, MouseEventArgs e)
    {
        _hoverCloseTimer.Stop();
    }

    private void OnPopupMouseLeave(object sender, MouseEventArgs e)
    {
        if (_hoverHoldActive)
        {
            _hoverCloseTimer.Stop();
            _hoverCloseTimer.Start();
        }
    }

    private void OnHoverCloseTick(object? sender, EventArgs e)
    {
        _hoverCloseTimer.Stop();
        if (!_hoverHoldActive)
            return;

        _hoverHoldActive = false;
        ClosePopoverAnimated(pushOutBar: _deferredExitForHoverHold || _service.Phase == PendingWidgetPhase.Exiting);
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        DetachPopupOwner();
        _popupClosing = false;
        _hoverCloseTimer.Stop();
        _hoverHoldActive = false;
        ResetPopupTransforms();
        PopupCard.MinHeight = 0;
        _lockedPopupHeight = 0;

        if (_deferredExitForHoverHold || _service.Phase == PendingWidgetPhase.Exiting)
        {
            if (!_exitAnimating)
                BeginExitAnimation();
        }
        else if (_service.Phase == PendingWidgetPhase.Hidden)
            Visibility = Visibility.Collapsed;
    }

    private void AttachPopupOwner()
    {
        DetachPopupOwner();
        var owner = Window.GetWindow(this);
        if (owner is null)
            return;

        _popupOwner = owner;
        owner.PreviewMouseDown += OnOwnerPreviewMouseDown;
        owner.PreviewKeyDown += OnOwnerPreviewKeyDown;
        owner.Deactivated += OnOwnerDismissImmediate;
        owner.LocationChanged += OnOwnerDismissImmediate;
        owner.SizeChanged += OnOwnerSizeChanged;
    }

    private void DetachPopupOwner()
    {
        if (_popupOwner is null)
            return;

        _popupOwner.PreviewMouseDown -= OnOwnerPreviewMouseDown;
        _popupOwner.PreviewKeyDown -= OnOwnerPreviewKeyDown;
        _popupOwner.Deactivated -= OnOwnerDismissImmediate;
        _popupOwner.LocationChanged -= OnOwnerDismissImmediate;
        _popupOwner.SizeChanged -= OnOwnerSizeChanged;
        _popupOwner = null;
    }

    private void OnOwnerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!ChangesPopup.IsOpen || _popupClosing)
            return;

        // Клик по кнопке списка обрабатывает сам OnTogglePopover (без двойного закрытия/открытия).
        if (ExpandedStatusButton.IsMouseOver || CollapsedListButton.IsMouseOver || PopupSurface.IsMouseOver)
            return;

        ClosePopoverAnimated(pushOutBar: _deferredExitForHoverHold || _service.Phase == PendingWidgetPhase.Exiting);
    }

    private void OnOwnerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !ChangesPopup.IsOpen || _popupClosing)
            return;

        ClosePopoverAnimated(pushOutBar: _deferredExitForHoverHold || _service.Phase == PendingWidgetPhase.Exiting);
        e.Handled = true;
    }

    private void OnOwnerDismissImmediate(object? sender, EventArgs e)
    {
        if (ChangesPopup.IsOpen)
            ChangesPopup.IsOpen = false;
    }

    private void OnOwnerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ChangesPopup.IsOpen)
            ChangesPopup.IsOpen = false;
    }
}
