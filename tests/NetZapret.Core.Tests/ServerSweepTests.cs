using NetZapret.Core;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Замер всех серверов — «Замерить все» и замер при запуске (07.10).
/// </summary>
public sealed class ServerSweepTests
{
    /// <summary>
    /// Движок меряет свои выходы не больше чем по два с одного входа: у Trust
    /// все страны на одном адресе, и пачка проверок разом закрывала его
    /// на минуту (28.09), а две разом он держит (07.10).
    /// </summary>
    [Fact]
    public void TheEngineMeasuresTwoPerEntry()
    {
        Assert.Equal(2, ServerSweep.PerEntry);
    }

    /// <summary>Замер при запуске стоит трафика и запросов к продавцам — по умолчанию выключен.</summary>
    [Fact]
    public void MeasuringOnStartIsOffByDefault()
    {
        Assert.False(new AppSettings().MeasureOnStart);
        Assert.False(AppSettings.Fresh.MeasureOnStart);
    }

    [Fact]
    public async Task SweepCoordinator_ManualCancelsBackgroundAndWaitsForRelease()
    {
        var coordinator = new SweepCoordinator();

        var bg = coordinator.TryBeginBackground(CancellationToken.None);
        Assert.NotNull(bg);
        Assert.False(bg.Token.IsCancellationRequested);

        var manualTask = coordinator.BeginManualAsync(CancellationToken.None);

        // Ручной замер немедленно отменяет фоновый и ждёт, пока тот освободит слот.
        Assert.True(bg.Token.IsCancellationRequested);
        await Task.Delay(30);
        Assert.False(manualTask.IsCompleted);

        bg.Dispose();

        using var manual = await manualTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(manual);
        Assert.Null(coordinator.TryBeginBackground(CancellationToken.None));
    }

    [Fact]
    public async Task SweepCoordinator_BackgroundSkipsWhileManualActive()
    {
        var coordinator = new SweepCoordinator();

        using (await coordinator.BeginManualAsync(CancellationToken.None))
        {
            Assert.Null(coordinator.TryBeginBackground(CancellationToken.None));
        }

        // После завершения ручного замера фоновый снова может взять слот.
        using var bg = coordinator.TryBeginBackground(CancellationToken.None);
        Assert.NotNull(bg);
    }

    [Fact]
    public async Task SweepCoordinator_ManualCancellationDuringWaitRestoresState()
    {
        var coordinator = new SweepCoordinator();
        var bg = coordinator.TryBeginBackground(CancellationToken.None);
        Assert.NotNull(bg);

        using var cancelManual = new CancellationTokenSource();
        var manualTask = coordinator.BeginManualAsync(cancelManual.Token);
        Assert.True(bg.Token.IsCancellationRequested);

        cancelManual.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manualTask);

        // Фоновый завершается — счётчик ожидающих ручных замеров не завис, новый фоновый проходит.
        bg.Dispose();

        using var nextBg = coordinator.TryBeginBackground(CancellationToken.None);
        Assert.NotNull(nextBg);
    }

    [Fact]
    public async Task SweepCoordinator_DoubleDisposeDoesNotCorruptGate()
    {
        var coordinator = new SweepCoordinator();
        var manual = await coordinator.BeginManualAsync(CancellationToken.None);
        manual.Dispose();
        manual.Dispose();

        using var bg = coordinator.TryBeginBackground(CancellationToken.None);
        Assert.NotNull(bg);
        bg.Dispose();
        bg.Dispose();

        using var secondManual = await coordinator.BeginManualAsync(CancellationToken.None);
        Assert.NotNull(secondManual);
    }
}
