using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using QuantumBook.Recorder;
using QuantumBook.Storage.Catalog;

namespace QuantumBook.App.Views;

/// <summary>Цвета окна «Данные» (docs/design/QUANTUM_DESIGN.md): у полосы суток и клеток календаря — одни.</summary>
internal static class DataBrushes
{
    public static readonly IImmutableSolidColorBrush Recorded = new ImmutableSolidColorBrush(Color.Parse("#3FB8FF"));
    public static readonly IImmutableSolidColorBrush Filled = new ImmutableSolidColorBrush(Color.Parse("#B48CFF"));
    public static readonly IImmutableSolidColorBrush Missing = new ImmutableSolidColorBrush(Color.Parse("#FFD45E"));
    public static readonly IImmutableSolidColorBrush Unknown = new ImmutableSolidColorBrush(Color.Parse("#6B7A90"));
    public static readonly IImmutableSolidColorBrush NoData = new ImmutableSolidColorBrush(Color.Parse("#1C3354"));
    public static readonly IImmutableSolidColorBrush Ahead = new ImmutableSolidColorBrush(Color.Parse("#0B1729"));
    public static readonly IImmutableSolidColorBrush Track = new ImmutableSolidColorBrush(Color.Parse("#12243D"));
    public static readonly IImmutableSolidColorBrush Normal = new ImmutableSolidColorBrush(Color.Parse("#3FB8FF"));
    public static readonly IImmutableSolidColorBrush Warn = new ImmutableSolidColorBrush(Color.Parse("#FFD45E"));
    public static readonly IImmutableSolidColorBrush Bad = new ImmutableSolidColorBrush(Color.Parse("#FF6B6B"));
    public static readonly ImmutablePen Hour = new(new ImmutableSolidColorBrush(Color.Parse("#08111F")), 1);
    public static readonly ImmutablePen Tick = new(new ImmutableSolidColorBrush(Color.Parse("#E8F1FF")), 2);
}

/// <summary>
/// Полоса суток 00–24 потока: запись — голубая, дозаполнено из архива — фиолетовая (поверх пропуска), пропуск — жёлтый
/// (поверх записи; самые короткие пропуск и дозаполнение видны хотя бы в 2 пикселя), данные есть, но дыры ещё не
/// посчитаны — серая, нет данных — тёмно-синяя, ещё не видно каталогу (сегодня) — фон.
/// Тонкие тёмные линии — каждые 6 часов.
/// </summary>
public sealed class DayStrip : Control
{
    public static readonly StyledProperty<IReadOnlyList<StripPart>?> PartsProperty =
        AvaloniaProperty.Register<DayStrip, IReadOnlyList<StripPart>?>(nameof(Parts));

    static DayStrip() => AffectsRender<DayStrip>(PartsProperty);

    public IReadOnlyList<StripPart>? Parts
    {
        get => GetValue(PartsProperty);
        set => SetValue(PartsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        context.FillRectangle(DataBrushes.NoData, new Rect(0, 0, width, height));
        foreach (var part in Parts ?? [])
        {
            var x = part.From * width;
            var w = (part.To - part.From) * width;
            if (part.Kind is StripKind.Missing or StripKind.Filled) w = Math.Max(w, 2); // короткий пропуск или дозаполнение видны
            if (w <= 0) continue;
            var brush = part.Kind switch
            {
                StripKind.Recorded => DataBrushes.Recorded,
                StripKind.Filled => DataBrushes.Filled,
                StripKind.Missing => DataBrushes.Missing,
                StripKind.Unknown => DataBrushes.Unknown,
                _ => DataBrushes.Ahead,
            };
            context.FillRectangle(brush, new Rect(Math.Min(x, width - w), 0, w, height));
        }

        for (var hour = 6; hour < 24; hour += 6)
        {
            var x = Math.Round(width * hour / 24) + 0.5;
            context.DrawLine(DataBrushes.Hour, new Point(x, 0), new Point(x, height));
        }
    }
}

/// <summary>Полоса «занято из бюджета» с отметками 80 % (предупреждение) и 95 % (удаление самого старого).</summary>
public sealed class BudgetBar : Control
{
    public static readonly StyledProperty<double> FractionProperty = AvaloniaProperty.Register<BudgetBar, double>(nameof(Fraction));

    public static readonly StyledProperty<BudgetLevel> LevelProperty = AvaloniaProperty.Register<BudgetBar, BudgetLevel>(nameof(Level));

    static BudgetBar() => AffectsRender<BudgetBar>(FractionProperty, LevelProperty);

    /// <summary>Занято / бюджет (больше 1 — бюджет превышен; полоса упирается в край).</summary>
    public double Fraction
    {
        get => GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    public BudgetLevel Level
    {
        get => GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        context.FillRectangle(DataBrushes.Track, new Rect(0, 0, width, height), 4);
        var fill = Math.Clamp(Fraction, 0, 1) * width;
        if (fill > 0)
        {
            var brush = Level switch
            {
                BudgetLevel.Critical => DataBrushes.Bad,
                BudgetLevel.Warning => DataBrushes.Warn,
                _ => DataBrushes.Normal,
            };
            context.FillRectangle(brush, new Rect(0, 0, fill, height), 4);
        }

        foreach (var percent in new[] { DiskBudget.WarnPercent, DiskBudget.ActPercent })
        {
            var x = Math.Round(width * percent / 100) + 0.5;
            context.DrawLine(DataBrushes.Tick, new Point(x, -2), new Point(x, height + 2));
        }
    }
}
