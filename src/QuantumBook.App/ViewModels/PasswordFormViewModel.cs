using CommunityToolkit.Mvvm.ComponentModel;
using QuantumBook.Core.Security;

namespace QuantumBook.App.ViewModels;

/// <summary>Пароль и повтор с оценкой надёжности: используется при создании профиля и смене пароля.</summary>
public class PasswordFormViewModel : ObservableObject
{
    private string _password = string.Empty;
    private string _repeat = string.Empty;

    public string Password
    {
        get => _password;
        set
        {
            if (SetProperty(ref _password, value))
            {
                OnPasswordChanged();
            }
        }
    }

    public string Repeat
    {
        get => _repeat;
        set
        {
            if (SetProperty(ref _repeat, value))
            {
                OnPasswordChanged();
            }
        }
    }

    public PasswordStrengthLevel Strength => PasswordStrength.Evaluate(Password);
    public string StrengthLabel => Password.Length == 0 ? "Не короче 8 символов" : PasswordStrength.Label(Strength);
    public bool Segment1 => Password.Length > 0 && Strength >= PasswordStrengthLevel.Weak;
    public bool Segment2 => Strength >= PasswordStrengthLevel.Fair;
    public bool Segment3 => Strength >= PasswordStrengthLevel.Good;
    public bool Segment4 => Strength >= PasswordStrengthLevel.Strong;
    public bool StrengthOk => PasswordStrength.IsAcceptable(Strength);
    public bool PasswordsMatch => Password.Length > 0 && Password == Repeat;

    public string Details => Password.Length == 0
        ? string.Empty
        : $"· {Password.Length} {Plural(Password.Length)}" + (Repeat.Length == 0 ? string.Empty : PasswordsMatch ? " · пароли совпадают" : " · пароли не совпадают");

    public string? Problem() => !StrengthOk
        ? "Пароль слишком простой: сделайте его длиннее или добавьте цифры и знаки."
        : !PasswordsMatch ? "Пароли не совпадают." : null;

    protected virtual void OnPasswordChanged()
    {
        OnPropertyChanged(nameof(Strength));
        OnPropertyChanged(nameof(StrengthLabel));
        OnPropertyChanged(nameof(Segment1));
        OnPropertyChanged(nameof(Segment2));
        OnPropertyChanged(nameof(Segment3));
        OnPropertyChanged(nameof(Segment4));
        OnPropertyChanged(nameof(StrengthOk));
        OnPropertyChanged(nameof(PasswordsMatch));
        OnPropertyChanged(nameof(Details));
    }

    private static string Plural(int n) => (n % 10, n % 100) switch
    {
        (1, not 11) => "символ",
        (2 or 3 or 4, not (12 or 13 or 14)) => "символа",
        _ => "символов",
    };
}
