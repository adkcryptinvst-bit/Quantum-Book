namespace QuantumBook.Core.Common;

/// <summary>
/// Папки Quantum Book на ПК. Корень по умолчанию — <c>C:\Quantum Book</c>;
/// для разработки и тестов его можно заменить переменной окружения <c>QUANTUM_BOOK_HOME</c>.
/// Путь к рыночным данным хранится в настройках, здесь только значение по умолчанию.
/// </summary>
public sealed class QuantumPaths
{
    public const string DefaultRoot = @"C:\Quantum Book";
    public const string HomeVariable = "QUANTUM_BOOK_HOME";

    public QuantumPaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
    }

    public static QuantumPaths FromEnvironment()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(HomeVariable);
        return new QuantumPaths(string.IsNullOrWhiteSpace(fromEnvironment) ? DefaultRoot : fromEnvironment);
    }

    public string Root { get; }
    public string ProfileDirectory => Path.Combine(Root, "profile");
    public string ProfileFile => Path.Combine(ProfileDirectory, "owner.json");
    public string WorkspaceDirectory => Path.Combine(Root, "workspace");
    public string SettingsFile => Path.Combine(WorkspaceDirectory, "settings.json");
    public string LogsDirectory => Path.Combine(Root, "logs");
    public string DefaultDataDirectory => Path.Combine(Root, "data");
    public string AppDirectory => Path.Combine(Root, "app");
}
