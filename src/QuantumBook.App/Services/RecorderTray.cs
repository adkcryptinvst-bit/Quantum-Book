using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using QuantumBook.App.ViewModels;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Recorder;

namespace QuantumBook.App.Services;

/// <summary>Что значок записи у часов умеет делать (реализует <see cref="RecorderFlow"/>).</summary>
internal interface IRecorderTrayActions
{
    void OpenWindow();
    void SetStartWithWindows(bool value);
    void SetKeepAwake(bool value);
    void Exit();
}

/// <summary>
/// Значок процесса записи у часов (ADR-0014): подсказка — состояние записи по биржам; меню — открыть окно, автозапуск,
/// запрет сна, остановка записи. Щелчок по значку открывает окно.
/// </summary>
internal sealed class RecorderTray : IDisposable
{
    private readonly TrayIcon _icon;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Func<MarketHost?> _market;

    public RecorderTray(IRecorderTrayActions actions, Func<MarketHost?> market, bool startWithWindows, bool keepAwake)
    {
        _market = market;
        var open = new NativeMenuItem("Открыть Quantum Book");
        open.Click += (_, _) => actions.OpenWindow();
        var autostart = Toggle("Запускать запись вместе с Windows", startWithWindows, actions.SetStartWithWindows);
        var awake = Toggle("Не давать ПК засыпать во время записи", keepAwake, actions.SetKeepAwake);
        var exit = new NativeMenuItem("Остановить запись");
        exit.Click += (_, _) => actions.Exit();

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(autostart);
        menu.Items.Add(awake);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        _icon = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://QuantumBook/Assets/quantum-book.ico"))),
            ToolTipText = "Quantum Book — запись",
            Menu = menu,
            IsVisible = true,
        };
        _icon.Clicked += (_, _) => actions.OpenWindow();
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
