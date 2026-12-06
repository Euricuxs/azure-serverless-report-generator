using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportJobQueue
{
    Task EnqueueAsync(ReportJob reportJob, CancellationToken cancellationToken = default);
}
