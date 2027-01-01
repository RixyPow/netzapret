using System.Text;
using System.Text.Json;
using NetZapret.Core;
namespace NetZapret.Supervisor;

/// <summary>Надзор не перезапускает себя: окно/трей предлагают обычный перезапуск через EngineControl.</summary>
public sealed record SubscriptionRefreshNotice(string Id, int SupervisorProcessId)
{
    public static string DefaultPath => AppPaths.RuntimePath("subscription-refresh.notice.json");
    public static void Write(int processId) =>
        Core.AtomicFile.WriteAllText(
            DefaultPath,
            JsonSerializer.Serialize(new SubscriptionRefreshNotice(Guid.NewGuid().ToString("N"), processId)));
    public static SubscriptionRefreshNotice? Load()
    {
        try { return File.Exists(DefaultPath) ? JsonSerializer.Deserialize<SubscriptionRefreshNotice>(File.ReadAllText(DefaultPath)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
