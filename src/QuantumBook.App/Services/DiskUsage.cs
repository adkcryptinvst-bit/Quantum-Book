namespace QuantumBook.App.Services;

public sealed record DiskReport(long UsedBytes, long? FreeBytes, string? Problem);

/// <summary>Сколько занимают рыночные данные и сколько свободно на диске.</summary>
internal static class DiskUsage
{
    public static Task<DiskReport> MeasureAsync(string dataPath) => Task.Run(() => Measure(dataPath));

    public static DiskReport Measure(string dataPath)
    {
        long? free = null;
        try
        {
            var root = Path.GetPathRoot(dataPath);
            if (!string.IsNullOrEmpty(root))
            {
                free = new DriveInfo(root).AvailableFreeSpace;
            }
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Свободное место не главное: просто не показываем.
        }

        if (!Directory.Exists(dataPath))
        {
            return new(0, free, null);
        }

        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            long used = 0;
            foreach (var file in new DirectoryInfo(dataPath).EnumerateFiles("*", options))
            {
                used += file.Length;
            }

            return new(used, free, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(0, free, exception.Message);
        }
    }
}
