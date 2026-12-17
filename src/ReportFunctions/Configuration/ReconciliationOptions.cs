namespace ReportFunctions.Configuration;

public sealed class ReconciliationOptions
{
    public const string SectionName = "Reconciliation";

    public const int DefaultPendingAgeMinutes = 15;

    public TimeSpan PendingAgeThreshold { get; set; } = TimeSpan.FromMinutes(DefaultPendingAgeMinutes);

    public string ExpectedContainerName { get; set; } = string.Empty;
}
