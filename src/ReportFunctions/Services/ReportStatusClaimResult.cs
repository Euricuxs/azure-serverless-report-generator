using ReportFunctions.Models;

namespace ReportFunctions.Services;

public enum ReportStatusClaimOutcome
{
    Claimed,
    LeaseReclaimed,
    AlreadyCompleted,
    AlreadyFailed,
    SubmissionFailed,
    ActiveLease,
    Missing,
    ConcurrencyConflict
}

public sealed record ReportStatusClaimResult(
    ReportStatusClaimOutcome Outcome,
    ReportStatusRecord? Record = null);