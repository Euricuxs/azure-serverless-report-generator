using System.Globalization;
using ReportFunctions.Configuration;

namespace ReportReconciliationTool;

internal static class ReconciliationToolConfiguration
{
    public static ReconciliationOptions CreateOptions(
        LocalSettings settings,
        CommandLineOptions arguments,
        string expectedContainerName) => new()
        {
            ExpectedContainerName = expectedContainerName,
            PendingAgeThreshold = arguments.PendingAgeThreshold ?? ReadPendingAgeThreshold(settings)
        };

    public static void Validate(
        ReportStorageOptions reportStorageOptions,
        ReportStatusStorageOptions statusStorageOptions)
    {
        var errors = ReportStorageOptions.Validate(reportStorageOptions)
            .Concat(ReportStatusStorageOptions.Validate(statusStorageOptions))
            .ToArray();
        if (errors.Length > 0)
        {
            throw new InvalidOperationException("Local storage configuration is invalid.");
        }
    }

    public static TimeSpan ReadPendingAgeThreshold(LocalSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var value = settings.Get("Reconciliation__PendingAgeThresholdMinutes");
        if (value is not null &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) &&
            minutes > 0)
        {
            return TimeSpan.FromMinutes(minutes);
        }

        return TimeSpan.FromMinutes(ReconciliationOptions.DefaultPendingAgeMinutes);
    }
}
