using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;

namespace QuantumBook.App.ViewModels;

/// <summary>Понятное сообщение, когда профиль нельзя прочитать. Файл не трогаем: решает владелец.</summary>
public sealed class ProblemViewModel
{
    public ProblemViewModel(string title, string message, string path, Action close)
    {
        Title = title;
        Message = message;
        Path = path;
        OpenFolderCommand = new RelayCommand(OpenFolder);
        CloseCommand = new RelayCommand(close);
    }

    public string Title { get; }
    public string Message { get; }
    public string Path { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand CloseCommand { get; }

    private void OpenFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Path}\"") { UseShellExecute = false })?.Dispose();
        }
    }
}
