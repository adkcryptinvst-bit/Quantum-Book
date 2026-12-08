using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using QuantumBook.App.Services;

namespace QuantumBook.App;

public sealed partial class QuantumBookApp : Application
{
    internal static SingleInstance? Instance { get; set; }

    private AppFlow? _flow;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _flow = new AppFlow(desktop);
            Instance?.Listen(() => Avalonia.Threading.Dispatcher.UIThread.Post(_flow.BringToFront));
            _flow.Start();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
