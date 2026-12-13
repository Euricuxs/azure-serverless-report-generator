using System.Text.RegularExpressions;

namespace ReportFunctions.Configuration;

public sealed class ReportStatusStorageOptions
{
    public const string SectionName = "ReportStatusStorage";

    public string ConnectionString { get; set; } = string.Empty;

    public string TableName { get; set; } = string.Empty;

    public static IReadOnlyList<string> Validate(ReportStatusStorageOptions? options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            errors.Add("ReportStatusStorage connection string is required.");
        }

        if (string.IsNullOrWhiteSpace(options.TableName))
        {
            errors.Add("ReportStatusStorage table name is required.");
        }
        else if (!Regex.IsMatch(options.TableName, "^[A-Za-z][A-Za-z0-9]{2,62}$", RegexOptions.CultureInvariant))
        {
            errors.Add("ReportStatusStorage table name must be 3-63 characters, start with a letter, and contain only letters and numbers.");
        }

        return errors;
    }
}