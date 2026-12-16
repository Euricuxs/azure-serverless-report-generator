namespace ReportFunctions.Services;

public enum ReportPoisonTransitionOutcome
{
    MarkedFailed,
    AlreadyCompleted,
    AlreadyFailed,
    SubmissionFailed,
    ActiveLease,
    Missing,
    ConcurrencyConflict
}

public sealed record ReportPoisonTransitionResult(ReportPoisonTransitionOutcome Outcome);