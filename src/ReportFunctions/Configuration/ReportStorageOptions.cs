using System.Text.RegularExpressions;

namespace ReportFunctions.Configuration;

public sealed class ReportStorageOptions
{
    public const string SectionName = "ReportStorage";

    public string ConnectionString { get; set; } = string.Empty;

    public string ContainerName { get; set; } = string.Empty;

    public static IReadOnlyList<string> Validate(ReportStorageOptions? options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            errors.Add("ReportStorage connection string is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ContainerName))
        {
            errors.Add("ReportStorage container name is required.");
        }
        else if (!IsValidContainerName(options.ContainerName))
        {
            errors.Add("ReportStorage container name must be 3-63 characters, use only lowercase letters, numbers, and hyphens, and start and end with a letter or number.");
        }

        return errors;
    }

    public static bool IsValidContainerName(string containerName)
    {
        return Regex.IsMatch(
            containerName,
            "^(?!.*--)[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$",
            RegexOptions.CultureInvariant);
    }
}
