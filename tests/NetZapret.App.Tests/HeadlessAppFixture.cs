using Avalonia;
using Avalonia.Headless;
using Xunit;

namespace NetZapret.App.Tests;

/// <summary>
/// Точка настройки <see cref="AppBuilder"/> для headless-сессии Avalonia 12
/// (без зависимости от отдельного пакета <c>Avalonia.Headless.XUnit</c>).
/// </summary>
public static class HeadlessTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = true,
            });
}

/// <summary>
/// Общая коллекционная фикстура xUnit: один раз поднимает headless-приложение Avalonia
/// с выделенным UI-потоком и корректно завершает его после прогона тестов.
/// </summary>
public sealed class HeadlessAppFixture : IDisposable
{
    private readonly HeadlessUnitTestSession _session;

    public HeadlessAppFixture()
    {
        _session = HeadlessUnitTestSession.StartNew(
            typeof(HeadlessTestAppBuilder),
            AvaloniaTestIsolationLevel.PerAssembly);
    }

    /// <summary>Выполняет синхронное действие на UI-потоке headless-приложения.</summary>
    public Task RunOnUiThreadAsync(Action action) =>
        _session.Dispatch(action, CancellationToken.None);

    /// <summary>Выполняет асинхронное действие на UI-потоке headless-приложения.</summary>
    public Task RunOnUiThreadAsync(Func<Task> action) =>
        _session.Dispatch(async () =>
        {
            await action();
            return true;
        }, CancellationToken.None);

    public void Dispose() => _session.Dispose();
}

[CollectionDefinition(Name)]
public sealed class HeadlessAppCollection : ICollectionFixture<HeadlessAppFixture>
{
    public const string Name = "AvaloniaHeadless";
}
