namespace ReportFunctions.Models;

public sealed class ReportJob
{
    public Guid Id { get; init; }

    public string ReportType { get; init; } = string.Empty;

    public ReportJobStatus Status { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}
