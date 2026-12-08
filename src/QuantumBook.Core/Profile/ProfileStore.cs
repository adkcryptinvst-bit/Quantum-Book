using System.Text.Json;
using QuantumBook.Core.Common;

namespace QuantumBook.Core.Profile;

public enum ProfileLoadStatus
{
    Missing,
    Loaded,
    Corrupt,
    UnsupportedVersion,
}

public sealed record ProfileLoadResult(ProfileLoadStatus Status, OwnerProfile? Profile, string? Problem);

/// <summary>
/// Чтение и запись <c>owner.json</c>. Повреждённый файл никогда не перезаписывается молча:
/// приложение показывает путь и причину, а решение принимает владелец.
/// </summary>
public sealed class ProfileStore(QuantumPaths paths)
{
    public string FilePath => paths.ProfileFile;

    public ProfileLoadResult Load()
    {
        if (!File.Exists(FilePath))
        {
            return new(ProfileLoadStatus.Missing, null, null);
        }

        OwnerProfile? profile;
        try
        {
            var bytes = File.ReadAllBytes(FilePath);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new(ProfileLoadStatus.Corrupt, null, "файл профиля не является объектом JSON");
            }

            if (document.RootElement.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.Number
                && version.TryGetInt32(out var number)
                && number != OwnerProfile.CurrentVersion)
            {
                return new(ProfileLoadStatus.UnsupportedVersion, null, $"профиль версии {number} создан другой версией приложения");
            }

            profile = document.Deserialize<OwnerProfile>(JsonFile.Options);
        }
        catch (JsonException exception)
        {
            return new(ProfileLoadStatus.Corrupt, null, "файл профиля не читается как JSON: " + exception.Message);
        }
        catch (IOException exception)
        {
            return new(ProfileLoadStatus.Corrupt, null, "файл профиля не открывается: " + exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            return new(ProfileLoadStatus.Corrupt, null, "нет доступа к файлу профиля: " + exception.Message);
        }

        if (profile is null)
        {
            return new(ProfileLoadStatus.Corrupt, null, "файл профиля пуст");
        }

        var problem = profile.Validate();
        return problem is null
            ? new(ProfileLoadStatus.Loaded, profile, null)
            : new(ProfileLoadStatus.Corrupt, null, problem);
    }

    public void Save(OwnerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var problem = profile.Validate();
        if (problem is not null)
        {
            throw new InvalidOperationException("Профиль не сохранён: " + problem);
        }

        JsonFile.WriteAtomic(FilePath, profile);
    }

    /// <summary>
    /// «Сбросить профиль»: файл не удаляется, а переименовывается в резервную копию.
    /// Рыночные данные, раскладки и журналы не трогаются.
    /// </summary>
    public string MoveToBackup(DateTimeOffset nowUtc)
    {
        var backup = Path.Combine(paths.ProfileDirectory, $"owner.reset-{nowUtc:yyyyMMdd-HHmmss}.json");
        File.Move(FilePath, backup, overwrite: false);
        return backup;
    }
}
