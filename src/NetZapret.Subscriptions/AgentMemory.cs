using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetZapret.Subscriptions;

/// <summary>
/// Каким именем назваться панели этой подписки — если не тем, что по умолчанию.
/// </summary>
/// <remarks>
/// <para>
/// Владелец, 24.09: «если подписка заработала, когда мы назвались Happ, пусть
/// и дальше при чтении называется Happ». Без памяти каждое чтение такой
/// подписки начиналось с заведомого 404 под именем sing-box — лишний запрос
/// и лишняя секунда на каждое обновление серверов.
/// </para>
/// <para>
/// Ключ — отпечаток ссылки, а не она сама: ссылка на подписку равносильна
/// паролю, и второй её копии в ещё одном файле быть не должно. Файл лежит
/// в runtime\ — вне репозитория и архива, обновление его не трогает.
/// </para>
/// </remarks>
public static class AgentMemory
{
    public static string DefaultPath => Core.AppPaths.RuntimePath("subscription-agents.json");

    /// <summary>Отпечаток ссылки: по нему её не восстановить.</summary>
    internal static string Key(Uri url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("NetZapret subscription:" + url.AbsoluteUri)))[..32]
            .ToLowerInvariant();

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Запомненное имя; <c>null</c> — спрашивать как обычно.</summary>
    public static string? Get(Uri url, string? path = null)
    {
        lock (Gate)
        {
            return TryRead(path ?? DefaultPath, out var all) && all.TryGetValue(Key(url), out var agent)
                ? agent
                : null;
        }
    }

    /// <summary>Запоминает имя; <c>null</c> — забыть, спрашивать как обычно.</summary>
    public static void Set(Uri url, string? agent, string? path = null)
    {
        var file = path ?? DefaultPath;
        var key = Key(url);

        lock (Gate)
        {
            // Если файл временно занят другим процессом, не перезаписываем его пустым словарём,
            // чтобы не потерять запомненные User-Agent остальных подписок.
            if (!TryRead(file, out var all))
                return;

            if (agent is null ? !all.Remove(key) : all.TryGetValue(key, out var was) && was == agent)
                return;

            if (agent is not null)
                all[key] = agent;

            try
            {
                Core.AtomicFile.WriteAllText(file, JsonSerializer.Serialize(all, JsonOptions));
            }
            catch (Exception)
            {
                // Не записалось — в следующий раз спросим как обычно и снова
                // найдём рабочее имя. Отказ здесь не повод ронять чтение подписки.
            }
        }
    }

    private static bool TryRead(string path, out Dictionary<string, string> result)
    {
        if (!File.Exists(path))
        {
            result = [];
            return true;
        }

        string text;
        try
        {
            text = Core.AtomicFile.ReadAllTextWithRetry(path, attempts: 5, delayMs: 30);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result = [];
            return false;
        }

        try
        {
            result = JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? [];
            return true;
        }
        catch (JsonException)
        {
            result = [];
            return true;
        }
    }
}
