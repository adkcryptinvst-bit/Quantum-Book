using Avalonia;
using Avalonia.Controls;

namespace QuantumBook.App.Views;

public sealed partial class QuantumMark : UserControl
{
    public static readonly StyledProperty<bool> SimpleProperty = AvaloniaProperty.Register<QuantumMark, bool>(nameof(Simple));

    public QuantumMark() => InitializeComponent();

    /// <summary>Упрощённый знак без полос (для 16 px).</summary>
    public bool Simple
    {
        get => GetValue(SimpleProperty);
        set => SetValue(SimpleProperty, value);
    }
}
