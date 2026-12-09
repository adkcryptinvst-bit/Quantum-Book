using Avalonia;
using QuantumBook.App.Services;

namespace QuantumBook.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Установка новой версии (scripts\update.ps1): ярлыки и канал обновлений, без окон и без второго экземпляра.
        if (args.Contains(UpdateCommands.Activate))
        {
            return UpdateCommands.RunActivate(args);
        }

        // Перезапуск на новую версию: ждём, пока старая копия допишет журнал и закроется.
        UpdateCommands.WaitForExit(args);

        // Процесс записи (ADR-0014): без окон, значок у часов. Вторая копия записи сразу завершается.
        // «--autostart» — автозапуск сборок PR #9: он тоже означает запись, без окна.
        if (args.Contains(RecorderFlow.Argument) || args.Contains(RecorderFlow.LegacyAutostartArgument))
        {
            using var recorder = SingleInstance.TryAcquireRecorder();
            if (recorder is null)
            {
                return 0;
            }

            QuantumBookApp.Role = AppRole.Recorder;
            try
            {
                return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
            }
            finally
            {
                recorder.ReleaseMutex();
            }
        }

        // Окно: только один экземпляр, повторный запуск выводит на передний план уже открытое окно.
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
