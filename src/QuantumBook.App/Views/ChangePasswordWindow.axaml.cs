namespace QuantumBook.App.Views;

public sealed partial class ChangePasswordWindow : QuantumDialogWindow
{
    public ChangePasswordWindow() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        PasswordBox.Focus();
    }
}
