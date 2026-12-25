using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace NetZapret.Gui;

/// <summary>
/// Поворот стрелки сворачивания.
/// </summary>
/// <remarks>
/// <para>
/// Стрелка рисуется фигурой (стиль <c>Chevron</c> в Theme/Controls.xaml),
/// а не знаком шрифта, и состояние у неё — угол поворота, а не текст.
/// Свёрнутая смотрит вправо, развёрнутая — вниз.
/// </para>
/// <para>
/// Помощник заведён ради единственного места, где живёт это «вправо-вниз».
/// Раскрывающихся карточек в окне пять, и когда каждая решала сама, они
/// разошлись: подписки рисовали «►/▼», маршруты и хосты «▸/▾». Разница
/// была не только в рисунке. Первой пары в Segoe UI нет вовсе — ни U+25B8,
/// ни U+25BE, — и Windows подменяла их чужим шрифтом, тогда как «►» U+25BA
/// и «▼» U+25BC в нём свои. Один жест выходил двумя гарнитурами, и владелец
/// увидел это как «стрелочки кривые».
/// </para>
/// </remarks>
internal static class Chevrons
{
    /// <summary>Угол для развёрнутого состояния.</summary>
    public const double Open = 90;

    /// <summary>Угол для свёрнутого.</summary>
    public const double Shut = 0;

    private static readonly Duration TurnDuration = new(TimeSpan.FromMilliseconds(170));

    private static readonly DoubleAnimation OpenAnim = Freeze(new DoubleAnimation(Shut, Open, TurnDuration)
    {
        EasingFunction = Motion.EaseOut,
        FillBehavior = FillBehavior.Stop,
    });

    private static readonly DoubleAnimation ShutAnim = Freeze(new DoubleAnimation(Open, Shut, TurnDuration)
    {
        EasingFunction = Motion.EaseOut,
        FillBehavior = FillBehavior.Stop,
    });

    private static DoubleAnimation Freeze(DoubleAnimation animation)
    {
        animation.Freeze();
        return animation;
    }

    /// <summary>Какой угол положен состоянию.</summary>
    public static double Angle(bool open) => open ? Open : Shut;

    /// <summary>
    /// Повернуть стрелку под состояние (плавно на загруженном элементе при включённых анимациях).
    /// </summary>
    /// <remarks>
    /// Заводит свой <see cref="RotateTransform"/> один раз на стрелку, а не правит
    /// замороженный из стиля; повторные повороты меняют угол на месте без новых
    /// выделений. При повторном щелчке на лету анимация стартует от текущего
    /// промежуточного угла и отпускает часы через <see cref="FillBehavior.Stop"/>.
    /// </remarks>
    public static void Turn(Path arrow, bool open)
    {
        arrow.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        double target = Angle(open);

        double from;
        if (arrow.RenderTransform is not RotateTransform { IsFrozen: false } turn)
        {
            // Стиль Chevron ставит замороженный RotateTransform(0): на первом щелчке
            // переносим стартовый угол в незамороженный экземпляр и анимируем сразу,
            // а не со второго клика.
            from = arrow.RenderTransform is RotateTransform prev ? prev.Angle : target;
            turn = new RotateTransform(target);
            arrow.RenderTransform = turn;

            if (!arrow.IsLoaded || !Motion.Enabled || Math.Abs(from - target) < 0.1)
                return;
        }
        else
        {
            if (!arrow.IsLoaded || !Motion.Enabled)
            {
                turn.BeginAnimation(RotateTransform.AngleProperty, null);
                turn.Angle = target;
                return;
            }

            from = turn.Angle;
            turn.Angle = target;

            if (Math.Abs(from - target) < 0.1)
            {
                turn.BeginAnimation(RotateTransform.AngleProperty, null);
                return;
            }
        }

        DoubleAnimation anim;
        if (open && Math.Abs(from - Shut) < 0.1)
        {
            anim = OpenAnim;
        }
        else if (!open && Math.Abs(from - Open) < 0.1)
        {
            anim = ShutAnim;
        }
        else
        {
            anim = Freeze(new DoubleAnimation(from, target, TurnDuration)
            {
                EasingFunction = Motion.EaseOut,
                FillBehavior = FillBehavior.Stop,
            });
        }

        turn.BeginAnimation(RotateTransform.AngleProperty, anim);
    }
}
