using ReportFunctions.Models;

namespace ReportFunctions.Services;

public static class ReportJobValidator
{
    public static ReportJob Normalize(ReportJob reportJob)
    {
        ArgumentNullException.ThrowIfNull(reportJob);

        return new ReportJob
        {
            Id = reportJob.Id,
            ReportType = reportJob.ReportType?.Trim() ?? string.Empty,
            Status = reportJob.Status,
            CreatedAt = reportJob.CreatedAt,
            CompletedAt = reportJob.CompletedAt
        };
    }

    public static IReadOnlyList<string> Validate(ReportJob reportJob)
    {
        ArgumentNullException.ThrowIfNull(reportJob);

        var errors = new List<string>();

        if (reportJob.Id == Guid.Empty)
        {
            errors.Add("Id is required.");
        }

        if (string.IsNullOrWhiteSpace(reportJob.ReportType))
        {
            errors.Add("ReportType is required.");
        }
        else if (reportJob.ReportType.Length > 100)
        {
            errors.Add("ReportType must be 100 characters or fewer.");
        }

        if (reportJob.Status != ReportJobStatus.Pending)
        {
            errors.Add("Status must be Pending.");
        }

        if (reportJob.CreatedAt == default)
        {
            errors.Add("CreatedAt is required.");
        }

        if (reportJob.Status == ReportJobStatus.Pending && reportJob.CompletedAt is not null)
        {
            errors.Add("CompletedAt must be null for a pending report job.");
        }

        return errors;
    }
}
