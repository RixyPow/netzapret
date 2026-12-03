namespace NetZapret.Core;

public sealed class LinuxDnsConflictException() : InvalidOperationException(Detail)
{
    public const int ExitStatus = 78;
    public const string Detail = "В systemd-resolved уже настроены домены DNS. Отключите «Использовать TUN для системного DNS» в профиле NetZapret или освободите DNS-маршрут другого подключения.";
}
