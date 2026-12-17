using ReportFunctions.Configuration;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportReconciliationService
{
    Task<ReconciliationReport> ReconcileAsync(
        ReconciliationOptions options,
        CancellationToken cancellationToken = default);
}
