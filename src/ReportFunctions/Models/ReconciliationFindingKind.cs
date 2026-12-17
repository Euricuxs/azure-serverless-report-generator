namespace ReportFunctions.Models;

public enum ReconciliationFindingKind
{
    PendingMayBeStuck,
    ExpiredProcessingLease,
    CompletedBlobMissing,
    CompletedBlobReferenceInvalid,
    CompletedBlobContentTypeMismatch,
    CompletedBlobLengthMismatch,
    NonCompletedReportHasBlob,
    OrphanBlobCandidate,
    UnknownBlobName,
    StatusRecordUnreadable,
    InspectionIncomplete
}
