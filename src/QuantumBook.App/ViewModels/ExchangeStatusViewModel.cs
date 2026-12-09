using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using QuantumBook.App.Services;
using QuantumBook.Exchanges.Transport;

namespace QuantumBook.App.ViewModels;

/// <summary>Строка «Bybit · доступна · 42 мс» в окне входа. Проверка раз в 30 секунд.</summary>
public sealed class ExchangeStatusViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private readonly string _url;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _stop = new();
    private DateTime _nextAllowedUtc = DateTime.MinValue;
    private bool _running;
    private PingResult _result = new(PingState.Checking, null, "проверка…");

    public ExchangeStatusViewModel(string name, string url)
    {
        Name = name;
        _url = url;
        _timer = new DispatcherTimer { Interval = Interval };
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public string Name { get; }

    public PingResult Result
    {
        get => _result;
        private set
        {
            if (SetProperty(ref _result, value))
            {
                OnPropertyChanged(nameof(Text));
                OnPropertyChanged(nameof(IsOk));
                OnPropertyChanged(nameof(IsLimited));
                OnPropertyChanged(nameof(IsFailed));
            }
        }
    }

    public string Text => Result.Text;
    public bool IsOk => Result.State == PingState.Ok;
    public bool IsLimited => Result.State == PingState.Limited;
    public bool IsFailed => Result.State == PingState.Failed;

    public void Start()
    {
        _timer.Start();
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_running || _stop.IsCancellationRequested || DateTime.UtcNow < _nextAllowedUtc)
        {
            return;
        }

        _running = true;
        try
        {
            var result = await ExchangePing.PingAsync(_url, _stop.Token);
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            if (result.RetryAfter is { } wait)
            {
                _nextAllowedUtc = DateTime.UtcNow + wait;
            }

            Result = result;
        }
        finally
        {
            _running = false;
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _stop.Cancel();
        _stop.Dispose();
    }
}
