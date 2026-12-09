using ReportFunctions.Models;

namespace ReportFunctions.Services;

public static class ReportBlobName
{
    public static string For(ReportJob reportJob)
    {
        ArgumentNullException.ThrowIfNull(reportJob);

        if (reportJob.Id == Guid.Empty)
        {
            throw new ArgumentException("Report job ID is required.", nameof(reportJob));
        }

        return $"reports/{reportJob.Id:N}.csv";
    }
}
