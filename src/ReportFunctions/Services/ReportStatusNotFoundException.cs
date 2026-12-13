namespace ReportFunctions.Services;

public sealed class ReportStatusNotFoundException : InvalidOperationException
{
    public ReportStatusNotFoundException(Guid reportId)
        : base($"Report status record '{reportId}' was not found.")
    {
        ReportId = reportId;
    }

    public Guid ReportId { get; }
}
