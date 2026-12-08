using Avalonia.Input;
using QuantumBook.App.Services;
using QuantumBook.App.ViewModels;

namespace QuantumBook.App.Views;

public sealed partial class LoginWindow : QuantumDialogWindow
{
    public LoginWindow()
    {
        InitializeComponent();
        Activated += (_, _) => UpdateCapsLock();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdateCapsLock();
        PasswordBox.Focus();
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        UpdateCapsLock();
    }

    private void UpdateCapsLock()
    {
        if (DataContext is LoginViewModel model)
        {
            model.CapsLockOn = NativeMethods.IsCapsLockOn();
        }
    }
}
