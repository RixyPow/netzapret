using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>Тонкая обёртка окна над <see cref="SupervisorJournal"/>.</summary>
internal static class Journal
{
    static Journal() => SupervisorJournal.Attach();

    /// <param name="source">Кто пишет: «конфиг», «подписка».</param>
    public static void Write(string source, string message) => SupervisorJournal.Write(source, message);
}
