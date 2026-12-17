using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NetZapret.Gui;

/// <summary>
/// Подсказка внутри пустого поля ввода.
/// </summary>
/// <remarks>
/// <para>
/// Рисуется шаблоном поля (Theme/Controls.xaml), а не надписью поверх него.
/// Прежде каждая подсказка была отдельным TextBlock с отступом 13,
/// подобранным на глаз, и курсор вставал на первую букву подсказки —
/// владелец 23.09 увидел это почти в каждом поле.
/// </para>
/// <para>
/// В шаблоне подсказка отсчитывается от того же места, что и текст, и никакой
/// разметке подбирать отступ уже не нужно. Прячется она тоже там — пока
/// в поле что-то есть, — так что код разделов больше её не касается.
/// </para>
/// <para>
/// Отступ подсказки в шаблоне я сперва посчитал на бумаге: рамка, отступ 11
/// и 2 у строки ввода — текст с 14-й точки. Это была моя ошибка, и курсор
/// после правки по-прежнему стоял за первой буквой (владелец, 01.10). WPF отдаёт
/// <c>Padding</c> поля ещё и прокрутке внутри шаблона, так что отступ
/// складывается дважды и текст начинается с 25,5, а подсказка стояла
/// на 16,5 — ровно ширина «С». Теперь отступ подсказки берётся из того же
/// <c>Padding</c>, а сходятся они проверкой замером (<c>HintTests</c>).
/// </para>
/// </remarks>
public static class Hint
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Hint), new PropertyMetadata(null, OnText));

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    /// <summary>
    /// Пусто ли в поле пароля — для шаблона, которому больше не по чему судить.
    /// </summary>
    /// <remarks>
    /// У <see cref="System.Windows.Controls.PasswordBox"/> пароль нарочно
    /// не свойство зависимости: к нему не привязаться и по нему не сработает
    /// триггер. Поэтому пустоту отмечаем сами, по событию ввода. Нужно ради
    /// поля ссылки подписки — оно скрытое, потому что ссылка равна паролю.
    /// </remarks>
    public static readonly DependencyProperty EmptyProperty = DependencyProperty.RegisterAttached(
        "Empty", typeof(bool), typeof(Hint), new PropertyMetadata(true));

    public static bool GetEmpty(DependencyObject element) => (bool)element.GetValue(EmptyProperty);

    public static void SetEmpty(DependencyObject element, bool value) => element.SetValue(EmptyProperty, value);

    /// <summary>
    /// Показывать кнопку сброса «×» и очищать непустое поле по клавише Esc.
    /// </summary>
    public static readonly DependencyProperty ClearableProperty = DependencyProperty.RegisterAttached(
        "Clearable", typeof(bool), typeof(Hint), new PropertyMetadata(false, OnClearable));

    public static bool GetClearable(DependencyObject element) => (bool)element.GetValue(ClearableProperty);

    public static void SetClearable(DependencyObject element, bool value) => element.SetValue(ClearableProperty, value);

    /// <summary>
    /// Показывать значок лупы слева внутри поля поиска.
    /// </summary>
    public static readonly DependencyProperty SearchProperty = DependencyProperty.RegisterAttached(
        "Search", typeof(bool), typeof(Hint), new PropertyMetadata(false));

    public static bool GetSearch(DependencyObject element) => (bool)element.GetValue(SearchProperty);

    public static void SetSearch(DependencyObject element, bool value) => element.SetValue(SearchProperty, value);

    /// <summary>Есть ли текст в очищаемом поле (для видимости кнопки «×» в шаблоне).</summary>
    public static readonly DependencyProperty HasTextProperty = DependencyProperty.RegisterAttached(
        "HasText", typeof(bool), typeof(Hint), new PropertyMetadata(false));

    public static bool GetHasText(DependencyObject element) => (bool)element.GetValue(HasTextProperty);

    public static void SetHasText(DependencyObject element, bool value) => element.SetValue(HasTextProperty, value);

    /// <summary>Команда кнопки «×» внутри шаблона TextBox.</summary>
    public static readonly RoutedCommand ClearCommand = new("ClearTextBox", typeof(Hint));

    static Hint()
    {
        CommandManager.RegisterClassCommandBinding(
            typeof(TextBox),
            new CommandBinding(ClearCommand, OnClearExecuted, OnCanClear));
    }

    private static void OnCanClear(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = sender is TextBox box && !box.IsReadOnly && box.IsEnabled && box.Text.Length > 0;
        e.Handled = true;
    }

    private static void OnClearExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (sender is not TextBox box || box.IsReadOnly || !box.IsEnabled)
            return;

        box.Clear();
        box.Focus();
        e.Handled = true;
    }

    private static void OnClearable(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox box)
            return;

        box.TextChanged -= OnClearableTextChanged;
        box.PreviewKeyDown -= OnClearablePreviewKeyDown;

        if (e.NewValue is true)
        {
            box.TextChanged += OnClearableTextChanged;
            box.PreviewKeyDown += OnClearablePreviewKeyDown;
            SetHasText(box, box.Text.Length > 0);
        }
        else
        {
            SetHasText(box, false);
        }
    }

    private static void OnClearableTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box)
            SetHasText(box, box.Text.Length > 0);
    }

    private static void OnClearablePreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Если поле пустое — Esc не перехватываем, чтобы он закрывал диалоговые окна (IsCancel).
        if (e.Key == Key.Escape && sender is TextBox { IsReadOnly: false, IsEnabled: true } box && box.Text.Length > 0)
        {
            box.Clear();
            e.Handled = true;
        }
    }

    private static void OnText(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not System.Windows.Controls.PasswordBox box)
            return;

        box.PasswordChanged -= OnPasswordChanged;
        box.PasswordChanged += OnPasswordChanged;
        SetEmpty(box, box.Password.Length == 0);
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.PasswordBox box)
            SetEmpty(box, box.Password.Length == 0);
    }
}
