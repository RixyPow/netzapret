using NetZapret.Desktop;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class SpeedViewModelTests
{
    [Fact]
    public async Task ShowsMeasuredValuesAndLeavesUnavailableResultsBlank()
    {
        var view = new SpeedViewModel(measure: (_, _) => Task.FromResult(new SpeedResult
        {
            PingMs = 17,
            DownMbps = 51,
            Problem = "Тестовая ошибка отдачи",
        }));

        await view.RunAsync();

        Assert.Contains("17", view.Delay);
        Assert.Contains("51", view.Download);
        Assert.Equal("—", view.Upload);
        Assert.Equal("Тестовая ошибка отдачи", view.Details);
        Assert.True(view.CanStart);
    }

    [Fact]
    public async Task StopCancelsTheRunningMeasurement()
    {
        var view = new SpeedViewModel(measure: async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new SpeedResult();
        });

        var operation = view.RunAsync();
        Assert.False(view.CanStart);

        view.Stop();
        await operation.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(view.CanStart);
        Assert.Equal("Замер остановлен", view.Phase);
    }
}
