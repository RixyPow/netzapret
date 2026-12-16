using System.Windows;
using System.Windows.Controls;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class AuditWave4Tests
{
    [Fact]
    public void Controls_HaveThemedCheckBox_AndCaptionSelectorOnSegment()
    {
        Sta.Run(() =>
        {
            var checkBoxStyle = Application.Current.TryFindResource(typeof(CheckBox)) as Style;
            Assert.NotNull(checkBoxStyle);
            Assert.Contains(checkBoxStyle!.Setters.OfType<Setter>(), s => s.Property == Control.TemplateProperty);

            var segmentStyle = Application.Current.TryFindResource("Segment") as Style;
            Assert.NotNull(segmentStyle);
            var templateSetter = segmentStyle!.Setters.OfType<Setter>().FirstOrDefault(s => s.Property == Control.TemplateProperty);
            Assert.NotNull(templateSetter);

            var radio = new RadioButton { Style = segmentStyle, Content = "Тест", IsChecked = true };
            radio.ApplyTemplate();
            var presenter = FindDescendant<ContentPresenter>(radio);
            Assert.NotNull(presenter);
            Assert.NotNull(presenter!.ContentTemplateSelector);
        });
    }

    [Fact]
    public void SecondaryDialogs_SupportEscapeClose_ViaIsCancel()
    {
        Sta.Run(() =>
        {
            AssertHasCancelButton(new DiscordTuneWindow());
            AssertHasCancelButton(new YoutubeTuneWindow());
            AssertHasCancelButton(new TunnelSettingsWindow());
            AssertHasCancelButton(new RoutesSettingsWindow());
        });
    }

    [Fact]
    public void TitleBarTheme_Follow_DoesNotThrowOffscreen_AndTracksMultipleCallsIdempotently()
    {
        Sta.Run(() =>
        {
            var w = new Window { WindowStyle = WindowStyle.SingleBorderWindow };
            TitleBarTheme.Follow(w);
            TitleBarTheme.Follow(w);
            TitleBarTheme.Apply(w);
        });
    }

    private static void AssertHasCancelButton(Window window)
    {
        var cancelButtons = FindLogicalDescendants<Button>(window).Where(b => b.IsCancel).ToList();
        Assert.NotEmpty(cancelButtons);
    }

    private static IEnumerable<T> FindLogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is T match)
                yield return match;

            if (child is DependencyObject dep)
            {
                foreach (var nested in FindLogicalDescendants<T>(dep))
                    yield return nested;
            }
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject =>
        FindDescendants<T>(root).FirstOrDefault();

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;

            foreach (var nested in FindDescendants<T>(child))
                yield return nested;
        }
    }
}
