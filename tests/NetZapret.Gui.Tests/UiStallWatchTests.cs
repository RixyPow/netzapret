using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Сторож подвисаний окна: отличать выход из сна от настоящего зависания UI.</summary>
public sealed class UiStallWatchTests
{
    /// <summary>
    /// Сон прямо внутри последнего answered.Wait(1 с) (отчёт NZ-DD8569, 12.12: 5 и 10 часов):
    /// после пробуждения поток окна отвечает сразу, цикл while не обновляет ownLate,
    /// поэтому CombineOwnLate обязан учесть длительность последнего ожидания.
    /// </summary>
    [Fact]
    public void Sleep_ending_on_signaled_wait_is_recognized_as_sleep_jump()
    {
        var ownLate = UiStallWatch.CombineOwnLate(TimeSpan.Zero, TimeSpan.FromHours(5));

        Assert.True(ownLate >= TimeSpan.FromHours(4));
        Assert.True(UiStallWatch.IsSleepJump(ownLate, TimeSpan.FromMilliseconds(203)));
    }

    /// <summary>Настоящее подвисание окна на 45 с без сна: Wait(1 с) тикает вовремя, запись не подавляется.</summary>
    [Fact]
    public void Real_ui_deadlock_with_zero_cpu_is_not_masked_as_sleep()
    {
        var ownLate = TimeSpan.Zero;
        for (int i = 0; i < 45; i++)
            ownLate = UiStallWatch.CombineOwnLate(ownLate, TimeSpan.FromMilliseconds(1015));

        ownLate = UiStallWatch.CombineOwnLate(ownLate, TimeSpan.FromMilliseconds(200));

        Assert.False(UiStallWatch.IsSleepJump(ownLate, TimeSpan.Zero));
    }

    /// <summary>Если сам процесс активно жёг процессор >= 5 с, это не сон — подвисание нужно записать.</summary>
    [Fact]
    public void Heavy_cpu_stall_is_not_masked_as_sleep()
    {
        var ownLate = UiStallWatch.CombineOwnLate(TimeSpan.Zero, TimeSpan.FromSeconds(40));

        Assert.False(UiStallWatch.IsSleepJump(ownLate, TimeSpan.FromSeconds(8)));
    }
}
