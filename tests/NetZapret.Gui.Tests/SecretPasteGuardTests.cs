using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Вставка текста длиннее 65 536 символов или многострочного конфига (YAML/JSON/ключи)
/// в PasswordBox должна перехватываться без падения SecureString (NZ-FB8EB5) и без
/// обрезания до первой строки.
/// </summary>
public sealed class SecretPasteGuardTests
{
    [Theory]
    [InlineData(0, 100, false)]
    [InlineData(1000, 59_000, false)]
    [InlineData(1000, 59_001, true)]
    [InlineData(0, 65_537, true)]
    public void WouldExceedLimit_checks_combined_length(int current, int incoming, bool expected) =>
        Assert.Equal(expected, SecretPasteGuard.WouldExceedLimit(current, incoming));

    [Theory]
    [InlineData("https://example.invalid/sub", false)]
    [InlineData("https://example.invalid/sub\r\n", false)]
    [InlineData("  https://example.invalid/sub\n", false)]
    [InlineData("mixed-port: 7890\nproxies:\n  - name: DE", true)]
    [InlineData("vless://a\r\nvless://b", true)]
    public void HasInternalLineBreak_distinguishes_multiline_configs_from_trailing_newlines(string text, bool expected) =>
        Assert.Equal(expected, SecretPasteGuard.HasInternalLineBreak(text));

    [Fact]
    public void Attach_cancels_oversized_and_multiline_paste_on_password_box_and_delivers_full_text()
    {
        Sta.Run(() =>
        {
            var box = new PasswordBox();
            string? captured = null;
            SecretPasteGuard.Attach(box, text => captured = text);

            Assert.Equal(SecretPasteGuard.SafePasswordBoxLimit, box.MaxLength);

            var huge = new string('a', 75_000);
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, huge);

            var args = new DataObjectPastingEventArgs(data, isDragDrop: false, formatToApply: DataFormats.UnicodeText)
            {
                RoutedEvent = DataObject.PastingEvent,
            };
            box.RaiseEvent(args);

            Assert.True(args.CommandCancelled);
            Assert.Equal(huge, captured);
            Assert.Equal(string.Empty, box.Password);

            // Многострочный YAML короче 60 КБ (например, 38 КБ mihomo) тоже перехватывается,
            // чтобы однострочный PasswordBox не обрезал его до первой строки.
            captured = null;
            var yaml = "mixed-port: 7890\nproxies:\n  - name: DE\n    type: trojan\n    server: de.example.invalid\n    port: 443\n    password: p";
            var yamlData = new DataObject();
            yamlData.SetData(DataFormats.UnicodeText, yaml);
            var yamlArgs = new DataObjectPastingEventArgs(yamlData, isDragDrop: false, formatToApply: DataFormats.UnicodeText)
            {
                RoutedEvent = DataObject.PastingEvent,
            };
            box.RaiseEvent(yamlArgs);

            Assert.True(yamlArgs.CommandCancelled);
            Assert.Equal(yaml, captured);

            // Обычная короткая однострочная вставка (даже с хвостовым переводом строки) не отменяется.
            captured = null;
            var small = new DataObject();
            small.SetData(DataFormats.UnicodeText, "https://example.invalid/sub\r\n");
            var smallArgs = new DataObjectPastingEventArgs(small, isDragDrop: false, formatToApply: DataFormats.UnicodeText)
            {
                RoutedEvent = DataObject.PastingEvent,
            };
            box.RaiseEvent(smallArgs);

            Assert.False(smallArgs.CommandCancelled);
            Assert.Null(captured);
        });
    }

    [Fact]
    public void SubscriptionAddWindow_handles_pasted_mihomo_yaml_and_preserves_file_parse_error_on_add()
    {
        Sta.Run(() =>
        {
            var win = new SubscriptionAddWindow([]);
            var urlBox = (PasswordBox)win.FindName("UrlBox");
            var urlSection = (FrameworkElement)win.FindName("UrlSection");
            var foundText = (TextBlock)win.FindName("Found");
            var problemText = (TextBlock)win.FindName("Problem");
            var onAdd = typeof(SubscriptionAddWindow).GetMethod("OnAdd", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var fill = typeof(SubscriptionAddWindow).GetMethod("Fill", BindingFlags.Instance | BindingFlags.NonPublic)!;

            // 1. Ошибка разбора файла не затирается общей ошибкой про пустую ссылку при нажатии «Добавить».
            fill.Invoke(win, ["proxies: []\nproxy-providers:\n  only_file:\n    type: file\n    path: ./a.yaml", "test", "В файле"]);
            Assert.Equal(Visibility.Visible, problemText.Visibility);
            var realError = problemText.Text;
            Assert.Contains("локальные файлы", realError, StringComparison.OrdinalIgnoreCase);

            onAdd.Invoke(win, [win, new RoutedEventArgs()]);
            Assert.Equal(realError, problemText.Text);
            Assert.Null(win.Request);

            // 2. Вставка многострочного YAML (< 60 КБ) в UrlBox перехватывается целиком и распознаётся.
            const string yaml = """
                proxies:
                  - name: "DE"
                    type: trojan
                    server: de.example.invalid
                    port: 443
                    password: secret
                    sni: de.example.invalid
                """;
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, yaml);
            var pasteArgs = new DataObjectPastingEventArgs(data, isDragDrop: false, formatToApply: DataFormats.UnicodeText)
            {
                RoutedEvent = DataObject.PastingEvent,
            };
            urlBox.RaiseEvent(pasteArgs);

            Assert.True(pasteArgs.CommandCancelled);
            Assert.Equal(Visibility.Collapsed, urlSection.Visibility);
            Assert.Equal(Visibility.Visible, foundText.Visibility);
            Assert.Contains("mihomo / Clash Meta", foundText.Text);

            // 3. YAML с несколькими proxy-providers распознаётся как MultipleSubscriptions.
            const string multiYaml = """
                proxy-providers:
                  sub_a:
                    type: http
                    url: https://sub.example.invalid/a
                  sub_b:
                    type: http
                    url: https://sub.example.invalid/b
                """;
            fill.Invoke(win, [multiYaml, "multi", "В файле"]);
            Assert.Equal(Visibility.Visible, foundText.Visibility);
            Assert.Contains("sub_a", foundText.Text);
            Assert.Contains("sub_b", foundText.Text);
        });
    }
}
