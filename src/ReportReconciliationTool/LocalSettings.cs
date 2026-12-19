using System.Text.Json;

namespace ReportReconciliationTool;

internal sealed class LocalSettings
{
    private readonly IReadOnlyDictionary<string, string> values;

    private LocalSettings(IReadOnlyDictionary<string, string> values) => this.values = values;

    public string? Get(string key) =>
        Environment.GetEnvironmentVariable(key) ??
        (values.TryGetValue(key, out var value) ? value : null);

    public static LocalSettings Load() =>
        LoadFromFile(FindLocalSettingsPath());

    internal static LocalSettings LoadFromFile(string? path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (path is null || !File.Exists(path))
        {
            return new LocalSettings(values);
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("Values", out var valuesElement) ||
            valuesElement.ValueKind != JsonValueKind.Object)
        {
            return new LocalSettings(values);
        }

        foreach (var property in valuesElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } value)
            {
                values[property.Name] = value;
            }
        }

        return new LocalSettings(values);
    }

    private static string? FindLocalSettingsPath()
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "ReportFunctions", "local.settings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
