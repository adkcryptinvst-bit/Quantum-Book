using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace QuantumBook.App.Views;

/// <summary>
/// Маленькое окно Quantum со своим заголовком: перетаскивание за заголовок, «свернуть», «закрыть», Esc — закрыть.
/// </summary>
public class QuantumDialogWindow : Window
{
    protected override Type StyleKeyOverride => typeof(Window);

    /// <summary>Закрывать окно клавишей Esc.</summary>
    public bool CloseOnEscape { get; set; } = true;

    public void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    public void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    public void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    public nint NativeHandle => TryGetPlatformHandle()?.Handle ?? 0;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (CloseOnEscape && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        base.OnKeyDown(e);
    }
}
