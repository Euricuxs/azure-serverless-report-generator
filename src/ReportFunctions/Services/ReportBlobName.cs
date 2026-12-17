using ReportFunctions.Models;

namespace ReportFunctions.Services;

public static class ReportBlobName
{
    public static string For(ReportJob reportJob)
    {
        ArgumentNullException.ThrowIfNull(reportJob);
        return For(reportJob.Id);
    }

    public static string For(Guid reportId)
    {
        if (reportId == Guid.Empty)
        {
            throw new ArgumentException("Report job ID is required.", nameof(reportId));
        }

        return $"reports/{reportId:N}.csv";
    }
}
