namespace NetZapret.Gui;

/// <summary>
/// Раздел окна, который умеет безопасно перечитать настройки с диска
/// после отката изменений в виджете «Неприменённые изменения».
/// </summary>
internal interface IConfigRefreshable
{
    void RefreshFromConfig();
}
