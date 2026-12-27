using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class AppSettingsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"netzapret-settings-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(_path))
            File.Delete(_path);
    }

    /// <summary>
    /// Место окна переживает запись и чтение (10.11): без него окно после
    /// перезапуска снова вставало посередине в 1080×720.
    /// </summary>
    [Fact]
    public void WindowPlaceSurvivesSaving()
    {
        var place = new WindowPlace { Left = -1700, Top = 40, Right = -200, Bottom = 1000, Maximized = true };

        new AppSettings { Window = place }.Save(_path);

        Assert.Equal(place, AppSettings.Load(_path).Window);

        // Прежний файл без поля — прежнее поведение, посередине.
        new AppSettings().Save(_path);
        Assert.Null(AppSettings.Load(_path).Window);
    }

    /// <summary>
    /// «Файла нет» и «файл не прочитался» — разные ответы (30.09): второй
    /// до того выдавал мастер первого запуска человеку, прошедшему его давно.
    /// </summary>
    [Fact]
    public void MissingAndUnreadableAreTold()
    {
        AppSettings.TryLoad(_path, out var missing);
        Assert.Equal(AppSettings.ReadResult.Missing, missing);

        File.WriteAllText(_path, "{ не json");
        AppSettings.TryLoad(_path, out var broken);
        Assert.Equal(AppSettings.ReadResult.Unreadable, broken);

        // Пустой файл — тот самый обрезанный на полпути записи: тоже не «прочитан».
        File.WriteAllText(_path, string.Empty);
        AppSettings.TryLoad(_path, out var empty);
        Assert.Equal(AppSettings.ReadResult.Unreadable, empty);

        new AppSettings { OnboardingDone = true }.Save(_path);
        var read = AppSettings.TryLoad(_path, out var fine);
        Assert.Equal(AppSettings.ReadResult.Read, fine);
        Assert.True(read.OnboardingDone);
    }

    /// <summary>
    /// Файл, занятый чужим чтением, записывается, когда его отпустят, —
    /// а не падает и не остаётся обрезанным.
    /// </summary>
    /// <remarks>
    /// Читатель отпускает файл из своего потока, а не продолжением задачи.
    /// Продолжение шло через общий пул, и на CI, где тесты идут параллельно
    /// и пул занят, оно запускалось позже, чем Save ждёт (десять попыток по
    /// 50 мс): 01.10 три падения подряд за 483–537 мс — Save сдавался
    /// с «Access to the path is denied», а очистка теста не могла удалить
    /// всё ещё открытый файл. Ошибка была в тесте: сон отдельного потока
    /// система не откладывает, как задачу в занятом пуле.
    /// </remarks>
    [Fact]
    public void SavingWaitsForAReaderAndLeavesNoTemp()
    {
        (AppSettings.Fresh with { PresetName = "до" }).Save(_path);

        var reader = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() =>
        {
            Thread.Sleep(150);
            reader.Dispose();
        });

        release.Start();

        (AppSettings.Fresh with { PresetName = "после" }).Save(_path);
        release.Join();

        Assert.Equal("после", AppSettings.Load(_path).PresetName);
        Assert.False(File.Exists(_path + ".tmp"));
    }

    /// <summary>
    /// WARP из запасного в выбор пути (01.10) — один раз и по смыслу прежнего выбора.
    /// </summary>
    [Theory]
    // Запасной при подписке — выключается, выбранный сервер остаётся.
    [InlineData("""{ "WarpEnabled": true, "SubscriptionUrl": "https://p/s", "PreferredServer": "NL" }""", false, "NL")]
    // Выбран сервером WARP — он и есть путь, выбор снимается.
    [InlineData("""{ "WarpEnabled": true, "SubscriptionUrl": "https://p/s", "PreferredServer": "Cloudflare WARP" }""", true, null)]
    // Без подписок WARP и был единственным выходом — остаётся.
    [InlineData("""{ "WarpEnabled": true }""", true, null)]
    // Уже переведённые — как записаны: включённый человеком WARP не сбрасывается.
    [InlineData("""{ "WarpIsPath": true, "WarpEnabled": true, "SubscriptionUrl": "https://p/s", "PreferredServer": "NL" }""", true, "NL")]
    public void WarpBecomesAPathOnce(string json, bool warp, string? preferred)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.Equal(warp, read.WarpEnabled);
        Assert.Equal(preferred, read.PreferredServer);
        Assert.True(read.WarpIsPath);
    }

    /// <summary>
    /// «Главная» на всю ширину — у каждой темы своё (20.10): выбор человека
    /// поверх выбора темы, совпавший с выбором темы не хранится.
    /// </summary>
    [Fact]
    public void HomeWidthIsChosenPerTheme()
    {
        var settings = new AppSettings();

        Assert.True(settings.HomeWide("dark", themeWide: true));
        Assert.False(settings.HomeWide("sloyka2", themeWide: false));

        var chosen = settings.WithHomeWide("sloyka2", wide: true, themeWide: false);
        Assert.True(chosen.HomeWide("sloyka2", themeWide: false));
        Assert.True(chosen.HomeWide("dark", themeWide: true));
        Assert.False(chosen.HomeWide("blissfield", themeWide: false));

        chosen.Save(_path);
        Assert.True(AppSettings.Load(_path).HomeWide("sloyka2", themeWide: false));

        // Вернул как задумано темой — запись снята, тема снова решает сама.
        var back = chosen.WithHomeWide("sloyka2", wide: false, themeWide: false);
        Assert.Null(back.HomeWideThemes);
    }

    /// <summary>Удалённая тема забывается: стояла — встаёт по умолчанию, её выбор ширины уходит (21.10).</summary>
    [Fact]
    public void ADeletedThemeIsForgotten()
    {
        var settings = (new AppSettings { Theme = "mine" })
            .WithHomeWide("mine", wide: true, themeWide: false)
            .WithHomeWide("other", wide: true, themeWide: false);

        var after = settings.WithoutTheme("mine");

        Assert.Null(after.Theme);
        Assert.False(after.HomeWide("mine", themeWide: false));
        Assert.True(after.HomeWide("other", themeWide: false));

        // Удалили не ту, что стоит, — стоящая остаётся.
        Assert.Equal("keep", (new AppSettings { Theme = "keep" }).WithoutTheme("mine").Theme);
    }

    /// <summary>
    /// Общий выключатель до 20.10 переходит в выбор для темы, стоявшей при нём;
    /// прочие темы решают сами.
    /// </summary>
    [Theory]
    [InlineData("""{ "HomeFullWidth": true, "Theme": "sloyka2" }""", "sloyka2")]
    [InlineData("""{ "HomeFullWidth": true }""", "dark")]
    public void TheOldWideSwitchGoesToTheThemeItWasOn(string json, string theme)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.False(read.HomeFullWidth);
        Assert.True(read.HomeWide(theme, themeWide: false));
        Assert.False(read.HomeWide("blissfield", themeWide: false));
    }

    /// <summary>Game filter выключается у всех один раз (01.10), а включённый после — остаётся.</summary>
    [Theory]
    [InlineData("""{ "GameFilter": true }""", false)]
    [InlineData("""{ "GameFilterReset": true, "GameFilter": true }""", true)]
    public void GameFilterIsTurnedOffOnce(string json, bool expected)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.Equal(expected, read.GameFilter);
        Assert.True(read.GameFilterReset);
    }

    /// <summary>
    /// Всех переводят на пресет по умолчанию один раз (03.10, тогда V11 Lite,
    /// с 19.10 — V12 Lite); выключенный десинк так и остаётся.
    /// </summary>
    [Theory]
    [InlineData("""{ "PresetName": "Universal V10" }""", AppSettings.DefaultPresetName)]
    [InlineData("""{ "PresetName": "Default v1 (game filter)" }""", AppSettings.DefaultPresetName)]
    [InlineData("""{ "PresetName": null }""", null)]
    [InlineData("""{ "PresetV11Lite": true, "PresetName": "Universal V10" }""", "Universal V10")]
    public void PresetIsMovedToV11LiteOnce(string json, string? expected)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.Equal(expected, read.PresetName);
        Assert.True(read.PresetV11Lite);
    }

    /// <summary>
    /// С V11 Lite на V12 Lite переводят один раз (19.10); прочие пресеты и выключенный десинк не трогают.
    /// Следом идут переводы 10.11, 07.12 и 27.12, и V12 Lite едет дальше, на V15 Lite.
    /// </summary>
    [Theory]
    [InlineData("""{ "PresetV11Lite": true, "PresetName": "Universal V11 Lite" }""", "Universal V15 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetName": "universal v11 lite" }""", "Universal V15 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV13": true, "PresetV14": true, "PresetV15": true, "PresetName": "Universal V11 Lite" }""", "Universal V12 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetName": "Universal V11" }""", "Universal V11")]
    [InlineData("""{ "PresetV11Lite": true, "PresetName": "white sni (circular)" }""", "white sni (circular)")]
    [InlineData("""{ "PresetV11Lite": true, "PresetName": null }""", null)]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": "Universal V11 Lite" }""", "Universal V11 Lite")]
    public void V11LiteIsMovedToV12LiteOnce(string json, string? expected)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.Equal(expected, read.PresetName);
        Assert.True(read.PresetV12Lite);
    }

    /// <summary>
    /// С V12 Lite на V13 Lite и с V12 на V13 переводят один раз (10.11); прочие пресеты и выключенный десинк не трогают.
    /// Без флагов PresetV14/PresetV15 переводы везут V13 дальше — на V15 / V15 Lite.
    /// </summary>
    [Theory]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": "Universal V12 Lite" }""", "Universal V15 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": "universal v12 lite" }""", "Universal V15 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": "Universal V12" }""", "Universal V15")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV14": true, "PresetV15": true, "PresetName": "Universal V12 Lite" }""", "Universal V13 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV14": true, "PresetV15": true, "PresetName": "Universal V12" }""", "Universal V13")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": "Universal V11" }""", "Universal V11")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": "white sni (circular)" }""", "white sni (circular)")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": null }""", null)]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetName": "Universal V12 Lite" }""", "Universal V12 Lite")]
    public void V12IsMovedToV13Once(string json, string? expected)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.Equal(expected, read.PresetName);
        Assert.True(read.PresetV13);
    }

    /// <summary>
    /// Подделки секций V12 и V12 Lite копируются на V13 и V13 Lite, прежние остаются,
    /// уже выбранные у V13 не перезаписываются, чужие пресеты не трогаются.
    /// </summary>
    [Fact]
    public void FakeSwapsFollowTheMoveToV13()
    {
        File.WriteAllText(_path, """
            {
              "PresetV11Lite": true, "PresetV12Lite": true, "PresetV14": true, "PresetV15": true, "PresetName": "Universal V12 Lite",
              "FakeSwaps": [
                { "Preset": "Universal V12 Lite", "Section": "discord.media (voice RTC)", "Slot": 0, "Blob": "tls_clienthello_5ka_ru.bin" },
                { "Preset": "Universal V12", "Section": "Голосовые звонки/чаты", "Slot": 1, "Blob": "stun2.bin" },
                { "Preset": "Universal V12", "Section": "Голосовые звонки/чаты", "Slot": 0, "Blob": "quic_initial_5ka_ru.bin" },
                { "Preset": "Universal V13", "Section": "Голосовые звонки/чаты", "Slot": 0, "Blob": "ACTIVE_DISCORD_UDP.bin" },
                { "Preset": "Universal V11 Lite", "Section": "discord.com", "Slot": 0, "Blob": "stun2.bin" }
              ]
            }
            """);

        var swaps = AppSettings.Load(_path).FakeSwaps;

        Assert.Equal(7, swaps.Count);
        Assert.Contains(new FakeSwap("Universal V12 Lite", "discord.media (voice RTC)", 0, "tls_clienthello_5ka_ru.bin"), swaps);
        Assert.Contains(new FakeSwap("Universal V13 Lite", "discord.media (voice RTC)", 0, "tls_clienthello_5ka_ru.bin"), swaps);
        Assert.Contains(new FakeSwap("Universal V13", "Голосовые звонки/чаты", 1, "stun2.bin"), swaps);
        Assert.Contains(new FakeSwap("Universal V13", "Голосовые звонки/чаты", 0, "ACTIVE_DISCORD_UDP.bin"), swaps);
        Assert.DoesNotContain(new FakeSwap("Universal V13", "Голосовые звонки/чаты", 0, "quic_initial_5ka_ru.bin"), swaps);
        Assert.Single(swaps, s => s.Section == "discord.com");
    }

    /// <summary>Вернувшийся на V12 Lite после перевода на нём и остаётся.</summary>
    [Fact]
    public void V12LiteChosenAfterTheMoveStays()
    {
        File.WriteAllText(_path, """{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetName": "Universal V12 Lite" }""");

        (AppSettings.Load(_path) with { PresetName = "Universal V12 Lite" }).Save(_path);

        Assert.Equal("Universal V12 Lite", AppSettings.Load(_path).PresetName);
    }

    /// <summary>
    /// С V13 и V13 YT FIX переводят на V14, с V13 Lite — на V14 Lite один раз (07.12);
    /// без PresetV15 цепочка везёт дальше на V15 / V15 Lite.
    /// </summary>
    [Theory]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV15": true, "PresetName": "Universal V13" }""", "Universal V14")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV15": true, "PresetName": "Universal V13 YT FIX" }""", "Universal V14")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV15": true, "PresetName": "universal v13 yt fix" }""", "Universal V14")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV15": true, "PresetName": "Universal V13 Lite" }""", "Universal V14 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV15": true, "PresetName": "universal v13 lite" }""", "Universal V14 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetName": "Universal V13" }""", "Universal V15")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetName": "Universal V13 Lite" }""", "Universal V15 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetName": "Universal V12" }""", "Universal V12")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetName": "white sni (circular)" }""", "white sni (circular)")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetName": null }""", null)]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "Universal V13 YT FIX" }""", "Universal V13 YT FIX")]
    public void V13IsMovedToV14Once(string json, string? expected)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.Equal(expected, read.PresetName);
        Assert.True(read.PresetV14);
    }

    /// <summary>
    /// Подделки секций V13 / V13 YT FIX копируются на V14 (с приоритетом активного пресета),
    /// а V13 Lite — на V14 Lite; уже выбранные у V14 не перезаписываются.
    /// </summary>
    [Fact]
    public void FakeSwapsFollowTheMoveToV14()
    {
        File.WriteAllText(_path, """
            {
              "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV15": true, "PresetName": "Universal V13 YT FIX",
              "FakeSwaps": [
                { "Preset": "Universal V13 Lite", "Section": "discord.media (voice RTC)", "Slot": 0, "Blob": "tls_clienthello_5ka_ru.bin" },
                { "Preset": "Universal V13 YT FIX", "Section": "Голосовые звонки/чаты", "Slot": 1, "Blob": "stun2.bin" },
                { "Preset": "Universal V13", "Section": "Голосовые звонки/чаты", "Slot": 1, "Blob": "quic_initial_5ka_ru.bin" },
                { "Preset": "Universal V13", "Section": "Голосовые звонки/чаты", "Slot": 0, "Blob": "quic_initial_5ka_ru.bin" },
                { "Preset": "Universal V14", "Section": "Голосовые звонки/чаты", "Slot": 0, "Blob": "ACTIVE_DISCORD_UDP.bin" }
              ]
            }
            """);

        var swaps = AppSettings.Load(_path).FakeSwaps;

        Assert.Contains(new FakeSwap("Universal V14 Lite", "discord.media (voice RTC)", 0, "tls_clienthello_5ka_ru.bin"), swaps);
        Assert.Contains(new FakeSwap("Universal V14", "Голосовые звонки/чаты", 1, "stun2.bin"), swaps);
        Assert.DoesNotContain(new FakeSwap("Universal V14", "Голосовые звонки/чаты", 1, "quic_initial_5ka_ru.bin"), swaps);
        Assert.Contains(new FakeSwap("Universal V14", "Голосовые звонки/чаты", 0, "ACTIVE_DISCORD_UDP.bin"), swaps);
        Assert.DoesNotContain(new FakeSwap("Universal V14", "Голосовые звонки/чаты", 0, "quic_initial_5ka_ru.bin"), swaps);
    }

    /// <summary>Вернувшийся на V13 YT FIX после перевода на нём и остаётся.</summary>
    [Fact]
    public void V13YtFixChosenAfterTheMoveStays()
    {
        File.WriteAllText(_path, """{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetName": "Universal V13 YT FIX" }""");

        (AppSettings.Load(_path) with { PresetName = "Universal V13 YT FIX" }).Save(_path);

        Assert.Equal("Universal V13 YT FIX", AppSettings.Load(_path).PresetName);
    }

    /// <summary>
    /// С V14 переводят на V15, с V14 Lite — на V15 Lite один раз (27.12);
    /// V15 Max никому не навязывается, прочие пресеты и выключенный десинк не трогаются.
    /// </summary>
    [Theory]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "Universal V14" }""", "Universal V15")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "universal v14" }""", "Universal V15")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "Universal V14 Lite" }""", "Universal V15 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "universal v14 lite" }""", "Universal V15 Lite")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "Universal V15 Max" }""", "Universal V15 Max")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "Universal V13" }""", "Universal V13")]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": null }""", null)]
    [InlineData("""{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetV15": true, "PresetName": "Universal V14" }""", "Universal V14")]
    public void V14IsMovedToV15Once(string json, string? expected)
    {
        File.WriteAllText(_path, json);

        var read = AppSettings.Load(_path);

        Assert.Equal(expected, read.PresetName);
        Assert.True(read.PresetV15);
    }

    /// <summary>Подделки секций V14 / V14 Lite копируются на V15 / V15 Lite без перезаписи уже выбранных.</summary>
    [Fact]
    public void FakeSwapsFollowTheMoveToV15()
    {
        File.WriteAllText(_path, """
            {
              "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "Universal V14",
              "FakeSwaps": [
                { "Preset": "Universal V14 Lite", "Section": "discord.media (voice RTC)", "Slot": 0, "Blob": "tls_clienthello_5ka_ru.bin" },
                { "Preset": "Universal V14", "Section": "Голосовые звонки/чаты", "Slot": 1, "Blob": "stun2.bin" },
                { "Preset": "Universal V14", "Section": "Голосовые звонки/чаты", "Slot": 0, "Blob": "quic_initial_5ka_ru.bin" },
                { "Preset": "Universal V15", "Section": "Голосовые звонки/чаты", "Slot": 0, "Blob": "ACTIVE_DISCORD_UDP.bin" }
              ]
            }
            """);

        var swaps = AppSettings.Load(_path).FakeSwaps;

        Assert.Contains(new FakeSwap("Universal V15 Lite", "discord.media (voice RTC)", 0, "tls_clienthello_5ka_ru.bin"), swaps);
        Assert.Contains(new FakeSwap("Universal V15", "Голосовые звонки/чаты", 1, "stun2.bin"), swaps);
        Assert.Contains(new FakeSwap("Universal V15", "Голосовые звонки/чаты", 0, "ACTIVE_DISCORD_UDP.bin"), swaps);
        Assert.DoesNotContain(new FakeSwap("Universal V15", "Голосовые звонки/чаты", 0, "quic_initial_5ka_ru.bin"), swaps);
    }

    /// <summary>Вернувшийся на V14 после перевода на нём и остаётся.</summary>
    [Fact]
    public void V14ChosenAfterTheMoveStays()
    {
        File.WriteAllText(_path, """{ "PresetV11Lite": true, "PresetV12Lite": true, "PresetV13": true, "PresetV14": true, "PresetName": "Universal V14" }""");

        (AppSettings.Load(_path) with { PresetName = "Universal V14" }).Save(_path);

        Assert.Equal("Universal V14", AppSettings.Load(_path).PresetName);
    }

    /// <summary>Вернувшийся на V11 Lite после перевода на нём и остаётся.</summary>
    [Fact]
    public void V11LiteChosenAfterTheMoveStays()
    {
        File.WriteAllText(_path, """{ "PresetV11Lite": true, "PresetName": "Universal V11 Lite" }""");

        (AppSettings.Load(_path) with { PresetName = "Universal V11 Lite" }).Save(_path);

        Assert.Equal("Universal V11 Lite", AppSettings.Load(_path).PresetName);
    }

    /// <summary>Свежие настройки с выбранным потом V10 ещё раз не переводятся.</summary>
    [Fact]
    public void FreshSettingsKeepAPresetChosenLater()
    {
        (AppSettings.Fresh with { PresetName = "Universal V10" }).Save(_path);

        Assert.Equal("Universal V10", AppSettings.Load(_path).PresetName);
    }

    /// <summary>
    /// Настройки с нуля, сохранённые с включённым game filter, не переводятся ещё раз.
    /// </summary>
    [Fact]
    public void FreshSettingsKeepAGameFilterTurnedOnLater()
    {
        (AppSettings.Fresh with { GameFilter = true }).Save(_path);

        Assert.True(AppSettings.Load(_path).GameFilter);
    }

    [Fact]
    public void SettingsSurviveRoundTrip()
    {
        // С отметками разовых переводов, как у настроек этой версии: без них
        // чтение перевело бы пресет на V11 Lite (PresetIsMovedToV11LiteOnce).
        var settings = AppSettings.Fresh with
        {
            SubscriptionUrl = "https://example.com/sub/token",
            Mode = OperatingMode.ProxyAll,
            PresetName = "Universal V6",
            PreferredServer = "🇷🇺 Hysteria2 | Россия",
            VerifyTraffic = true,
        };

        settings.Save(_path);
        var loaded = AppSettings.Load(_path);

        Assert.Equal(OperatingMode.ProxyAll, loaded.Mode);
        Assert.Equal("Universal V6", loaded.PresetName);
        Assert.Equal("🇷🇺 Hysteria2 | Россия", loaded.PreferredServer);
        Assert.True(loaded.VerifyTraffic);
    }

    /// <summary>
    /// Тема хранится строкой, и неизвестное значение читается как тёмная.
    /// </summary>
    /// <remarks>
    /// Настройки старше выбора тем поля вовсе не содержат, и падать на этом
    /// нельзя: тёмная была единственной, она же и остаётся умолчанием.
    /// </remarks>
    /// <summary>
    /// Выключатели пишутся один раз — своими полями. Вычисляемый блок
    /// «Engines» ложился рядом вторым местом тех же настроек, спорящим
    /// с первым; при чтении он и так выводится заново.
    /// </summary>
    [Fact]
    public void EnginesAreNotWrittenButSurviveRoundTrip()
    {
        new AppSettings().With(new Rules.EngineChoice { Desync = false, Tunnel = true }).Save(_path);

        Assert.DoesNotContain("\"Engines\"", File.ReadAllText(_path));

        var read = AppSettings.Load(_path).Engines;

        Assert.False(read.Desync);
        Assert.True(read.Tunnel);
    }

    /// <summary>
    /// Вид меню трея: у старых настроек, где полей ещё нет, — размытие
    /// и плотность 60 %, то, что владелец видел 24.09. Выбор человека
    /// переживает сохранение.
    /// </summary>
    [Fact]
    public void TrayLookDefaultsToBlurAndSurvivesRoundTrip()
    {
        File.WriteAllText(_path, "{ \"DnsServer\": \"8.8.8.8\" }");

        var old = AppSettings.Load(_path);

        Assert.True(old.TrayBlur);
        Assert.Equal(60, old.TrayDensity);

        (old with { TrayBlur = false, TrayDensity = 90 }).Save(_path);
        var read = AppSettings.Load(_path);

        Assert.False(read.TrayBlur);
        Assert.Equal(90, read.TrayDensity);
    }

    /// <summary>
    /// Прежнее умолчание 8.8.8.8 переводится на 8.8.4.4 (27.09): у многих
    /// операторов первый закрыт по DoH. Прочий выбор человека не трогается.
    /// </summary>
    [Fact]
    public void OldGoogleDefaultMovesToOpenAddress()
    {
        File.WriteAllText(_path, "{ \"DnsServer\": \"8.8.8.8\" }");
        Assert.Equal("8.8.4.4", AppSettings.Load(_path).DnsServer);

        File.WriteAllText(_path, "{ \"DnsServer\": \"1.1.1.1\" }");
        Assert.Equal("1.1.1.1", AppSettings.Load(_path).DnsServer);

        Assert.Equal("8.8.4.4", new AppSettings().DnsServer);
    }

    /// <summary>
    /// Выбравший Mullvad переходит на Google: Mullvad убран из резолверов
    /// 10.10, и без него в списке DoH шёл бы на адрес без имени.
    /// </summary>
    [Fact]
    public void RemovedMullvadMovesToGoogle()
    {
        File.WriteAllText(_path, "{ \"DnsServer\": \"194.242.2.2\" }");
        Assert.Equal("8.8.4.4", AppSettings.Load(_path).DnsServer);
        Assert.Null(NetZapret.Proxy.DnsSurvey.ByAddress("194.242.2.2"));
    }

    [Fact]
    public void ThemeSurvivesAndDefaultsToDark()
    {
        new AppSettings { Theme = "light" }.Save(_path);

        Assert.Equal("light", AppSettings.Load(_path).Theme);

        // Файл без поля — ровно то, что лежит у всех, кто ставил до 0.5.5.
        File.WriteAllText(_path, """{ "Mode": "Selective" }""");

        Assert.Null(AppSettings.Load(_path).Theme);
    }

    [Fact]
    public void ModeIsStoredAsNameNotNumber()
    {
        // Число в файле настроек поехало бы при любой вставке значения
        // в середину перечисления, причём молча.
        new AppSettings { Mode = OperatingMode.ProxyAll }.Save(_path);

        Assert.Contains("ProxyAll", File.ReadAllText(_path));
    }

    [Fact]
    public void MissingFileGivesDefaults()
    {
        var settings = AppSettings.Load(Path.Combine(Path.GetTempPath(), $"nope-{Guid.NewGuid():N}.json"));

        Assert.Equal(OperatingMode.Selective, settings.Mode);
        Assert.True(settings.ProxyOnly);

        // Пресет по умолчанию задан, а не пуст: с пустым первый запуск молча
        // остаётся без десинка, и человек узнаёт об этом по неоткрывающимся
        // сайтам, а не из настроек.
        Assert.Equal(AppSettings.DefaultPresetName, settings.PresetName);
    }

    [Fact]
    public void CorruptedFileGivesDefaultsInsteadOfThrowing()
    {
        // Иначе испорченный файл настроек не даст программе запуститься вовсе.
        File.WriteAllText(_path, "{ это не json");

        Assert.Equal(OperatingMode.Selective, AppSettings.Load(_path).Mode);
    }

    [Fact]
    public void NullPresetMeansDesyncIsNotStarted()
    {
        var withoutPreset = new AppSettings { PresetName = null };

        Assert.Equal("не запускать", withoutPreset.DescribePreset());
        Assert.False(withoutPreset.NeedsDesync);
    }

    [Fact]
    public void OutOfTheBoxThereIsAPresetAndNoChosenServer()
    {
        var settings = new AppSettings();

        Assert.Equal(AppSettings.DefaultPresetName, settings.DescribePreset());
        Assert.True(settings.NeedsDesync);
        Assert.Equal("авто (по задержке)", settings.DescribeServer());
    }
}

public class PreferredServerTests
{
    private static ProxyServer Server(string tag) => new()
    {
        Protocol = ProxyProtocol.Hysteria2,
        Tag = tag,
        Host = "example.com",
        Port = 4443,
        Credential = "PLACEHOLDER",
        Security = "tls",
    };

    private static JsonElement Selector(string? preferred)
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler()
            .Compile(engine.RuleSet, [Server("Россия"), Server("США")], new SingBoxOptions
            {
                PreferredServerTag = preferred,
            }).Json;

        return JsonDocument.Parse(json).RootElement
            .GetProperty("outbounds").EnumerateArray()
            .Single(o => o.GetProperty("type").GetString() == "selector")
            .Clone();
    }

    [Fact]
    public void PinnedServerBecomesTheSelectorDefault()
    {
        Assert.Equal("США", Selector("США").GetProperty("default").GetString());
    }

    [Fact]
    public void WithoutPinTheLatencyTestIsUsed()
    {
        Assert.Equal("auto-latency", Selector(null).GetProperty("default").GetString());
    }

    [Fact]
    public void StaleServerNameFallsBackToLatencyTest()
    {
        // Тег мог остаться в настройках от прежней подписки. Ссылка
        // на отсутствующий outbound не дала бы конфигу запуститься вовсе.
        Assert.Equal("auto-latency", Selector("Сервер которого больше нет").GetProperty("default").GetString());
    }
}
