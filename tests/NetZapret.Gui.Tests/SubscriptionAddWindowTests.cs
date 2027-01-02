using System.Windows;
using System.Windows.Controls;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Окно добавления подписки (01.10): разметка разбирается, тип переключает поля.</summary>
public sealed class SubscriptionAddWindowTests
{
    [Fact]
    public void The_window_is_created_and_shows_subscription_fields_first()
    {
        Sta.Run(() =>
        {
            var window = new SubscriptionAddWindow([]);

            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("SubscriptionFields")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("KeyFields")).Visibility);
        });
    }

    [Fact]
    public void Choosing_keys_swaps_the_fields()
    {
        Sta.Run(() =>
        {
            var window = new SubscriptionAddWindow([]);

            ((ComboBox)window.FindName("KindBox")).SelectedIndex = 1;

            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("SubscriptionFields")).Visibility);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("KeyFields")).Visibility);
        });
    }

    [Fact]
    public void Custom_user_agent_field_is_shown_only_for_custom_preset()
    {
        Sta.Run(() =>
        {
            var window = new SubscriptionAddWindow([]);
            var box = (ComboBox)window.FindName("UserAgentBox");
            var custom = (FrameworkElement)window.FindName("CustomUserAgentSection");

            Assert.Equal(Visibility.Collapsed, custom.Visibility);
            box.SelectedIndex = box.Items.Count - 1;
            Assert.Equal(Visibility.Visible, custom.Visibility);
            box.SelectedIndex = 1;
            Assert.Equal(Visibility.Collapsed, custom.Visibility);
        });
    }

    [Fact]
    public void Edit_window_restores_saved_user_agent_and_hides_url_section_for_local()
    {
        Sta.Run(() =>
        {
            var customWin = new SubscriptionEditWindow("Sub", [], isLocal: false, "custom", "MyUA/1.0");
            Assert.Equal(Visibility.Visible, ((FrameworkElement)customWin.FindName("CustomUserAgentSection")).Visibility);
            Assert.Equal("MyUA/1.0", ((TextBox)customWin.FindName("CustomUserAgentBox")).Text);

            var localWin = new SubscriptionEditWindow("Local", [], isLocal: true, "v2rayn", null);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)localWin.FindName("UrlSection")).Visibility);
        });
    }
}

/// <summary>Окно выбора программы (01.10): разметка разбирается.</summary>
public sealed class ProgramPickerWindowTests
{
    [Fact]
    public void The_picker_is_created_without_throwing()
    {
        Sta.Run(() => Assert.NotNull(new ProgramPickerWindow()));
    }
}
