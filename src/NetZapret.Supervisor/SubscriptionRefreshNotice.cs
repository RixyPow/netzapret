using System.Text;
using System.Text.Json;
namespace NetZapret.Supervisor;

/// <summary>Надзор не перезапускает себя: окно/трей предлагают обычный перезапуск через EngineControl.</summary>
public sealed record SubscriptionRefreshNotice(string Id, int SupervisorProcessId)
{
    public static string DefaultPath => Path.Combine("runtime", "subscription-refresh.notice.json");
    public static void Write(int processId)
    {
        string path = DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var moved = false;

        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new SubscriptionRefreshNotice(Guid.NewGuid().ToString("N"), processId)), new UTF8Encoding(false));

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    moved = true;
                    return;
                }
                catch (Exception ex) when (SupervisorState.IsBusy(ex) && attempt < 5)
                {
                    Thread.Sleep(20 * attempt);
                }
            }
        }
        finally
        {
            if (!moved)
            {
                try { File.Delete(temp); }
                catch (Exception) { }
            }
        }
    }
    public static SubscriptionRefreshNotice? Load()
    {
        try { return File.Exists(DefaultPath) ? JsonSerializer.Deserialize<SubscriptionRefreshNotice>(File.ReadAllText(DefaultPath)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
