using Avalonia.Platform.Storage;

namespace QuantumBook.App.Views;

public sealed partial class FirstRunWindow : QuantumDialogWindow
{
    public FirstRunWindow() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        PasswordBox.Focus();
    }

    public async Task<string?> PickFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Папка рыночных данных",
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
