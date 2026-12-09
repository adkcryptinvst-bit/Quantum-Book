using System.Globalization;

namespace QuantumBook.App.Services;

internal static class Format
{
    public static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public static string Gigabytes(long bytes) =>
        (bytes / 1024d / 1024d / 1024d).ToString(bytes < 10L * 1024 * 1024 * 1024 ? "0.0" : "0", Russian);

    public static string Megabytes(long bytes) =>
        (bytes / 1024d / 1024d).ToString(bytes < 10L * 1024 * 1024 ? "0.0" : "0", Russian);

    public static string Countdown(TimeSpan value)
    {
        var seconds = (int)Math.Ceiling(value.TotalSeconds);
        return string.Create(Russian, $"{seconds / 60}:{seconds % 60:00}");
    }

    public static string AutoLock(int? minutes) => minutes switch
    {
        null => "выключена",
        60 => "1 час",
        { } m => string.Create(Russian, $"{m} мин"),
    };

    public static string Version =>
        typeof(Format).Assembly.GetName().Version is { } v ? string.Create(Russian, $"v{v.Major}.{v.Minor}.{v.Build}") : "v?";
}
