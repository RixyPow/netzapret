using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Вставка текста длиннее 65 536 символов в PasswordBox не должна ронять приложение
/// с ArgumentOutOfRangeException внутри SecureString (отчёт NZ-FB8EB5, 12.12).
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

    [Fact]
    public void Attach_cancels_oversized_paste_on_password_box_and_delivers_full_text()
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

            // Обычная короткая вставка не отменяется.
            captured = null;
            var small = new DataObject();
            small.SetData(DataFormats.UnicodeText, "https://example.invalid/sub");
            var smallArgs = new DataObjectPastingEventArgs(small, isDragDrop: false, formatToApply: DataFormats.UnicodeText)
            {
                RoutedEvent = DataObject.PastingEvent,
            };
            box.RaiseEvent(smallArgs);

            Assert.False(smallArgs.CommandCancelled);
            Assert.Null(captured);
        });
    }
}
