using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NetZapret.Core.PendingChanges;
using NetZapret.Supervisor;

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
    private bool _wantSpin;
    private bool _spinning;
    private bool _seen;
    private int _lastCount;
    private double _lockedPopupHeight;
    private Window? _popupOwner;

    /// <summary>Поколения анимации ухода и Popover: отменённые анимации игнорируют устаревшие Completed.</summary>
    private int _exitAnimGen;
    private int _popupAnimGen;

    public PendingChangesBar()
    {
        InitializeComponent();

        _hoverCloseTimer = new DispatcherTimer { Interval = HoverHoldCloseDelay };
        _hoverCloseTimer.Tick += OnHoverCloseTick;

        OnScreen.Watch(this, seen =>
        {
            _seen = seen;
            SyncSpin();
        });

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Поднимается при изменении видимости полосы — чтобы главное окно показало/скрыло верхний градиент.</summary>
    public event Action<bool>? BarVisibilityChanged;

    /// <summary>Текущее состояние Hover-Hold (для тестов).</summary>
    internal bool IsHoverHoldActive => _hoverHoldActive;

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
        bool changed = _compact != compact;
        _compact = compact;
        ExpandedPanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CollapsedPanel.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        // Если сейчас идёт вращение спиннера, переносим часы на видимую иконку.
        if (changed && _wantSpin)
            SyncSpin(forceRebind: true);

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
        Motion.Changed -= OnMotionChanged;
        Motion.Changed += OnMotionChanged;
        Subscribe();
        SyncFromService();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Motion.Changed -= OnMotionChanged;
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

        bool badgeWasVisible = ExpandedBadge.Visibility == Visibility.Visible;
        string badgeText = count > 99 ? "99+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ExpandedCountText.Text = badgeText;
        ExpandedStatusButton.ToolTip = $"Изменения, ожидающие перезапуск движка ({count})";
        CollapsedCountText.Text = badgeText;
        CollapsedListButton.ToolTip = $"Изменения, ожидающие перезапуск движка ({count})";
        bool countBumped = badgeWasVisible && count > _lastCount && count > 0;
        _lastCount = count;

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

        if (countBumped && badgeVisibility == Visibility.Visible && Motion.Enabled && IsLoaded)
            PopBadge();

        bool hasRevertible = groups.Any(g => g.Items.Any(i => i.CanRevert));
        CancelAllButton.Visibility = !_hoverHoldActive && hasRevertible ? Visibility.Visible : Visibility.Collapsed;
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
                    CancelAllButton.Visibility = hasRevertible ? Visibility.Visible : Visibility.Collapsed;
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

    private static readonly DoubleAnimation PopBadgeAnim = FreezeAnim(
        new DoubleAnimation(1.18, 1.0, new Duration(TimeSpan.FromMilliseconds(160)))
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.Stop,
        });

    private static readonly DoubleAnimation SpinAnim = FreezeAnim(
        new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(900)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        });

    private static DoubleAnimation FreezeAnim(DoubleAnimation animation)
    {
        animation.Freeze();
        return animation;
    }

    /// <summary>Короткий отклик счётчика, когда добавляется ещё одна неприменённая правка.</summary>
    private void PopBadge()
    {
        var scale = _compact ? CollapsedBadgeScale : ExpandedBadgeScale;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, PopBadgeAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, PopBadgeAnim);
    }

    /// <summary>Полоса въезжает слева: съезжает по X и проявляется, освобождая часы по завершении.</summary>
    private void BeginEnterAnimation()
    {
        double offset = _compact ? 66.0 : 236.0;
        BarSlide.X = 0;
        BarVisualRoot.Opacity = 1;

        var slide = new DoubleAnimation(-offset, 0, EnterDuration)
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.Stop,
        };
        var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.Stop,
        };
        slide.Freeze();
        fade.Freeze();

        BarSlide.BeginAnimation(TranslateTransform.XProperty, slide);
        BarVisualRoot.BeginAnimation(OpacityProperty, fade);
    }

    private void OnMotionChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        SyncSpin();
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
        BarVisualRoot.IsHitTestVisible = false;
        BarVisibilityChanged?.Invoke(false);

        double offset = _compact ? 66.0 : 236.0;
        double fromX = BarSlide.X;
        double fromOpacity = BarVisualRoot.Opacity;

        var slide = new DoubleAnimation(fromX, -offset, ExitDuration)
        {
            EasingFunction = Motion.EaseIn,
            BeginTime = beginDelay ?? TimeSpan.Zero,
        };
        var fade = new DoubleAnimation(fromOpacity, 0, new Duration(TimeSpan.FromMilliseconds(240)))
        {
            EasingFunction = Motion.EaseIn,
            BeginTime = beginDelay ?? TimeSpan.Zero,
        };
        fade.Freeze();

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
        BarVisualRoot.IsHitTestVisible = true;
    }

    private void ResetPopupTransforms()
    {
        PopupSlide.BeginAnimation(TranslateTransform.XProperty, null);
        PopupSlide.X = 0;
        PopupSurface.BeginAnimation(OpacityProperty, null);
        PopupSurface.Opacity = 1;
        PopupSurface.IsHitTestVisible = true;
    }

    private void StartSpin()
    {
        _wantSpin = true;
        SyncSpin();
    }

    private void StopSpin()
    {
        _wantSpin = false;
        SyncSpin();
    }

    /// <summary>
    /// Вращает только видимую иконку перезапуска и только пока окно на экране:
    /// вторая скрытая копия и свёрнутое окно не гоняют бесконечные часы WPF впустую.
    /// </summary>
    private void SyncSpin(bool forceRebind = false)
    {
        bool shouldSpin = _wantSpin && _seen && Motion.Enabled;

        if (!shouldSpin)
        {
            if (!_spinning)
                return;

            _spinning = false;
            ExpandedSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            ExpandedSpin.Angle = 0;
            CollapsedSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            CollapsedSpin.Angle = 0;
            return;
        }

        if (_spinning && !forceRebind)
            return;

        _spinning = true;
        var active = _compact ? CollapsedSpin : ExpandedSpin;
        var inactive = _compact ? ExpandedSpin : CollapsedSpin;

        inactive.BeginAnimation(RotateTransform.AngleProperty, null);
        inactive.Angle = 0;

        active.BeginAnimation(RotateTransform.AngleProperty, SpinAnim);
    }

    private void OnTogglePopover(object sender, RoutedEventArgs e)
    {
        // Если Popover открыт и не в процессе закрытия — закрываем; если нажали повторно
        // во время короткой анимации закрытия — перебиваем закрытие и плавно открываем обратно.
        if (ChangesPopup.IsOpen && !_popupClosing)
        {
            ClosePopoverAnimated(pushOutBar: _deferredExitForHoverHold || _service.Phase == PendingWidgetPhase.Exiting);
            return;
        }

        _popupAnimGen++;
        _popupClosing = false;
        _hoverHoldActive = false;
        _hoverCloseTimer.Stop();
        ResetPopupTransforms();
        SyncFromService();
        if (_service.Phase != PendingWidgetPhase.Dirty)
        {
            ChangesPopup.IsOpen = false;
            return;
        }

        AttachPopupOwner();
        ChangesPopup.IsOpen = true;

        if (!Motion.Enabled || !IsLoaded)
            return;

        // Popover выезжает из кнопки списка: сдвиг по X плюс мягкое проявление,
        // без удержания часов после завершения (FillBehavior.Stop) и в собственном темпе 1×.
        Motion.PopupOpen(
            PopupSurface,
            PopupSlide,
            fromX: -18,
            fromY: 0,
            ms: (int)PopupOpenDuration.TimeSpan.TotalMilliseconds,
            scaleBySpeed: false);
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
            _popupAnimGen++;
            _popupClosing = false;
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

        int gen = ++_popupAnimGen;
        _popupClosing = true;
        _hoverCloseTimer.Stop();
        PopupSurface.IsHitTestVisible = false;

        var slide = new DoubleAnimation(PopupSlide.X, -18, PopupCloseDuration) { EasingFunction = Motion.EaseIn };
        var fade = new DoubleAnimation(PopupSurface.Opacity, 0, new Duration(TimeSpan.FromMilliseconds(160)))
        {
            EasingFunction = Motion.EaseIn,
        };
        fade.Freeze();

        slide.Completed += (_, _) =>
        {
            if (!_popupClosing || _popupAnimGen != gen)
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
        _popupAnimGen++;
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
