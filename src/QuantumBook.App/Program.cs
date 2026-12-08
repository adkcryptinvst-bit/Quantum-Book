using Avalonia;
using QuantumBook.App.Services;

namespace QuantumBook.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Только один экземпляр: повторный запуск выводит на передний план уже открытое окно.
        using var instance = SingleInstance.TryAcquire();
        if (instance is null)
        {
            SingleInstance.SignalExisting();
            return 0;
        }

        QuantumBookApp.Instance = instance;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    // Используется и дизайнером Avalonia.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<QuantumBookApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
