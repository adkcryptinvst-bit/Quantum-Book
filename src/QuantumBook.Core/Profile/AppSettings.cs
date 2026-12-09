using System.Text.Json;
using QuantumBook.Core.Common;

namespace QuantumBook.Core.Profile;

/// <summary>Настройки рабочего места: <c>C:\Quantum Book\workspace\settings.json</c>.</summary>
public sealed record AppSettings
{
    public const int CurrentVersion = 1;
    public const int MinDiskBudgetGb = 10;
    public const int MaxDiskBudgetGb = 10_000;

    public int Version { get; init; } = CurrentVersion;
    public required string DataPath { get; init; }
    public int DiskBudgetGb { get; init; } = 300;
    public IReadOnlyList<string> Markets { get; init; } = ["Bybit:BTCUSDT-PERP", "Binance:BTCUSDT-PERP"];
    public string Theme { get; init; } = "quantum";

    /// <summary>Закрытие окна сворачивает приложение в значок у часов, запись рынка идёт дальше (этап 4А).</summary>
    public bool RunInBackground { get; init; } = true;

    /// <summary>Пока идёт запись, Windows не уходит в сон сама (экран гаснуть может).</summary>
    public bool KeepAwakeWhileRecording { get; init; } = true;

    /// <summary>Запуск вместе с Windows: запись продолжается после перезагрузки без участия владельца (Q16).</summary>
    public bool StartWithWindows { get; init; } = true;

    public static AppSettings Default(QuantumPaths paths) => new() { DataPath = paths.DefaultDataDirectory };

    public string? Validate()
    {
        if (Version != CurrentVersion) return $"версия настроек {Version}, ожидается {CurrentVersion}";
        if (string.IsNullOrWhiteSpace(DataPath) || !Path.IsPathFullyQualified(DataPath)) return "путь к данным должен быть полным, например C:\\Quantum Book\\data";
        if (DiskBudgetGb < MinDiskBudgetGb || DiskBudgetGb > MaxDiskBudgetGb) return $"бюджет диска должен быть от {MinDiskBudgetGb} до {MaxDiskBudgetGb} ГБ";
        return null;
    }
}

public sealed class SettingsStore(QuantumPaths paths)
{
    public string FilePath => paths.SettingsFile;

    /// <summary>Читает настройки. Если файла нет или он повреждён — настройки по умолчанию и описание проблемы.</summary>
    public (AppSettings Settings, string? Problem) Load()
    {
        if (!File.Exists(FilePath))
        {
            return (AppSettings.Default(paths), null);
        }

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(FilePath), JsonFile.Options);
            if (settings is null)
            {
                return (AppSettings.Default(paths), "файл настроек пуст");
            }

            var problem = settings.Validate();
            return problem is null ? (settings, null) : (AppSettings.Default(paths), "настройки не приняты: " + problem);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return (AppSettings.Default(paths), "настройки не прочитаны: " + exception.Message);
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problem = settings.Validate();
        if (problem is not null)
        {
            throw new InvalidOperationException("Настройки не сохранены: " + problem);
        }

        JsonFile.WriteAtomic(FilePath, settings);
    }
}
