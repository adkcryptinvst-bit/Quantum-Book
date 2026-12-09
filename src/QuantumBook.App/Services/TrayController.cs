using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using QuantumBook.App.ViewModels;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.App.Services;

/// <summary>Что значок у часов умеет делать с приложением (реализует <see cref="AppFlow"/>).</summary>
internal interface ITrayActions
{
    void ShowWindow();
    void ShowDiagnostics();
    void Exit();
    void SetStartWithWindows(bool value);
    void SetKeepAwake(bool value);
    void SetRunInBackground(bool value);
}

/// <summary>
/// Значок у часов (этап 4А): запись идёт, пока приложение запущено, даже без окон. Подсказка значка — состояние
/// записи по биржам, меню — открыть, диагностика, настройки фоновой записи, выход.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly TrayIcon _icon;
    private readonly NativeMenuItem _autostart;
    private readonly NativeMenuItem _awake;
    private readonly NativeMenuItem _background;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Func<MarketHost?> _market;

    public TrayController(ITrayActions actions, Func<MarketHost?> market, bool startWithWindows, bool keepAwake, bool runInBackground)
    {
        _market = market;
        var open = new NativeMenuItem("Открыть Quantum Book");
        open.Click += (_, _) => actions.ShowWindow();
        var diagnostics = new NativeMenuItem("Диагностика записи");
        diagnostics.Click += (_, _) => actions.ShowDiagnostics();
        _autostart = Toggle("Запускать вместе с Windows", startWithWindows, actions.SetStartWithWindows);
        _awake = Toggle("Не давать ПК засыпать во время записи", keepAwake, actions.SetKeepAwake);
        _background = Toggle("Закрытие окна — запись продолжается в фоне", runInBackground, actions.SetRunInBackground);
        var exit = new NativeMenuItem("Выход (запись остановится)");
        exit.Click += (_, _) => actions.Exit();

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(diagnostics);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_autostart);
        menu.Items.Add(_awake);
        menu.Items.Add(_background);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        _icon = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://QuantumBook/Assets/quantum-book.ico"))),
            ToolTipText = "Quantum Book",
            Menu = menu,
            IsVisible = true,
        };
        _icon.Clicked += (_, _) => actions.ShowWindow();
        if (Application.Current is { } app)
        {
            TrayIcon.SetIcons(app, [_icon]);
        }

        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    public void Refresh()
    {
        // Подсказка значка в Windows ограничена 127 символами.
        var text = "Quantum Book — " + Summary(_market());
        _icon.ToolTipText = text.Length > 127 ? text[..127] : text;
    }

    /// <summary>«запись: Binance норма, Bybit нет связи» или «запись не идёт».</summary>
    public static string Summary(MarketHost? market)
    {
        if (market is null) return "запись не идёт";
        var parts = market.Venues.Select(v =>
        {
            if (v.Session?.Latest is not { } frame) return $"{v.Name} {v.Startup ?? "запуск"}";
            var trades = frame.Streams.FirstOrDefault(s => s.Role == StreamRole.Trades);
            return trades is null ? $"{v.Name} запуск" : $"{v.Name} {MarketText.State(trades.State)}";
        });
        return "запись: " + string.Join(", ", parts);
    }

    private static NativeMenuItem Toggle(string header, bool value, Action<bool> changed)
    {
        var item = new NativeMenuItem(header) { ToggleType = MenuItemToggleType.CheckBox, IsChecked = value };
        item.Click += (_, _) =>
        {
            item.IsChecked = !item.IsChecked;
            changed(item.IsChecked);
        };
        return item;
    }

    public void Dispose()
    {
        _timer.Stop();
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
