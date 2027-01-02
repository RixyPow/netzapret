using Xunit;

// Тесты оболочки Avalonia делят один headless UI-поток и изолируют AppPaths через IsolatedAppPaths,
// поэтому параллельный запуск тестовых классов здесь намеренно отключён.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
