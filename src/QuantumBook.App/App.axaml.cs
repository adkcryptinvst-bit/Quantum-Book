using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using QuantumBook.App.Services;

namespace QuantumBook.App;

/// <summary>Роль процесса (ADR-0014): окно программы или фоновая запись рынка.</summary>
internal enum AppRole
{
    Window = 1,
    Recorder,
}

public sealed partial class QuantumBookApp : Application
{
    internal static SingleInstance? Instance { get; set; }

    internal static AppRole Role { get; set; } = AppRole.Window;

    private AppFlow? _flow;
    private RecorderFlow? _recorder;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Role == AppRole.Recorder)
            {
                _recorder = new RecorderFlow(desktop);
                _recorder.Start();
            }
            else
            {
                _flow = new AppFlow(desktop);
                Instance?.Listen(() => Avalonia.Threading.Dispatcher.UIThread.Post(_flow.BringToFront));
                _flow.Start();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
