namespace NetZapret.App.ViewModels;

/// <summary>
/// Заглушка для разделов волн 2–3 переноса на Avalonia: показывает назначение раздела
/// и конкретный этап его подключения.
/// </summary>
public sealed class SectionPlaceholderViewModel : PageViewModelBase
{
    public SectionPlaceholderViewModel(
        string pageTitle,
        string waveBadge,
        string iconKey,
        string description,
        IReadOnlyList<string> plannedItems)
    {
        PageTitle = pageTitle;
        WaveBadge = waveBadge;
        IconKey = iconKey;
        Description = description;
        PlannedItems = plannedItems;
    }

    public override string PageTitle { get; }

    public string WaveBadge { get; }

    public string IconKey { get; }

    public string Description { get; }

    public IReadOnlyList<string> PlannedItems { get; }
}
