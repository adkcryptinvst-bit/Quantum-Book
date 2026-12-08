using CommunityToolkit.Mvvm.Input;
using QuantumBook.Core.Profile;

namespace QuantumBook.App.ViewModels;

public sealed class ChangePasswordViewModel : PasswordFormViewModel
{
    private readonly OwnerAuthService _auth;
    private string? _error;
    private bool _busy;

    public ChangePasswordViewModel(OwnerAuthService auth)
    {
        _auth = auth;
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !_busy);
    }

    public event Action? Saved;

    public AsyncRelayCommand SaveCommand { get; }

    public string? Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);

    protected override void OnPasswordChanged()
    {
        base.OnPasswordChanged();
        Error = null;
    }

    private async Task SaveAsync()
    {
        var problem = Problem();
        if (problem is not null)
        {
            Error = problem;
            return;
        }

        _busy = true;
        SaveCommand.NotifyCanExecuteChanged();
        try
        {
            var password = Password;
            await Task.Run(() => _auth.ChangePassword(password));
            Saved?.Invoke();
        }
        catch (ArgumentException exception)
        {
            Error = exception.Message;
        }
        finally
        {
            _busy = false;
            SaveCommand.NotifyCanExecuteChanged();
        }
    }
}
