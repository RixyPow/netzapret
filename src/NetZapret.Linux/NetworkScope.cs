namespace NetZapret.Linux;

internal static class NetworkScope
{
    public static string Namespace() => new FileInfo("/proc/self/ns/net").LinkTarget
        ?? throw new InvalidOperationException("Не удалось определить пространство имён сети.");

    public static string BootId() => File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
}
