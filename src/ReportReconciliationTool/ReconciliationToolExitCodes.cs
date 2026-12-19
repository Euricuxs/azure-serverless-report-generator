using ReportFunctions.Models;

namespace ReportReconciliationTool;

internal static class ReconciliationToolExitCodes
{
    public const int Success = 0;
    public const int OperationalFailure = 1;
    public const int Incomplete = 2;

    public static int ForReport(ReconciliationReport report) =>
        report.IsComplete ? Success : Incomplete;
}
