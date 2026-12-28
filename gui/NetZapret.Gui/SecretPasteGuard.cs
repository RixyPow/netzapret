using System.Windows;
using System.Windows.Controls;

namespace NetZapret.Gui;

/// <summary>
/// Защита <see cref="PasswordBox"/> от падения WPF при вставке текста длиннее 65 536 символов
/// (<c>SecureString.InsertAt: Capacity exceeds maximum capacity</c>, отчёт NZ-FB8EB5, 12.12).
/// </summary>
/// <remarks>
/// Внутренний <see cref="System.Security.SecureString"/> у <see cref="PasswordBox"/> имеет
/// жёсткий предел 65 536 знаков. Если пользователь вставляет по Ctrl+V большой список ключей
/// или файл подписки целиком, перехватываем вставку до <c>TextEditorCopyPaste.Paste</c> и
/// передаём текст обработчику окна, не роняя приложение.
/// </remarks>
public static class SecretPasteGuard
{
    /// <summary>Безопасный предел длины для <see cref="PasswordBox"/> с запасом ниже 65 536.</summary>
    public const int SafePasswordBoxLimit = 60_000;

    /// <summary>Превысит ли добавление <paramref name="incomingLength"/> символов безопасный порог.</summary>
    public static bool WouldExceedLimit(int currentLength, int incomingLength) =>
        incomingLength > SafePasswordBoxLimit
        || (long)currentLength + incomingLength > SafePasswordBoxLimit;

    /// <summary>
    /// Есть ли внутри вставляемого текста переносы строк (кроме ведущих/хвостовых).
    /// Однострочный <see cref="PasswordBox"/> при обычной вставке молча обрезает
    /// всё после первого перевода строки — так ломалась вставка YAML/JSON и списков ключей короче 60 КБ.
    /// </summary>
    public static bool HasInternalLineBreak(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        return text.Trim('\r', '\n', ' ', '\t').IndexOfAny(['\r', '\n']) >= 0;
    }

    /// <summary>Нужно ли перехватить вставку вместо штатной записи в <see cref="PasswordBox"/>.</summary>
    public static bool ShouldIntercept(int currentLength, string incoming) =>
        WouldExceedLimit(currentLength, incoming.Length) || HasInternalLineBreak(incoming);

    /// <summary>Извлекает текст из буфера события вставки; <c>null</c>, если текста нет.</summary>
    public static string? ExtractText(IDataObject? data)
    {
        if (data is null)
            return null;

        if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string unicode)
            return unicode;

        if (data.GetDataPresent(DataFormats.Text) && data.GetData(DataFormats.Text) is string plain)
            return plain;

        return null;
    }

    /// <summary>
    /// Ставит <see cref="PasswordBox.MaxLength"/> и перехватывает слишком длинную
    /// или многострочную вставку через <see cref="DataObject.PastingEvent"/>.
    /// </summary>
    public static void Attach(PasswordBox box, Action<string> onInterceptedPaste)
    {
        box.MaxLength = SafePasswordBoxLimit;

        DataObject.AddPastingHandler(box, (_, e) =>
        {
            var incoming = ExtractText(e.DataObject);
            if (incoming is null)
                return;

            if (!ShouldIntercept(box.Password.Length, incoming))
                return;

            e.CancelCommand();
            onInterceptedPaste(incoming);
        });
    }
}
