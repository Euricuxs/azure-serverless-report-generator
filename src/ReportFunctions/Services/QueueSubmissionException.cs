using Azure;

namespace ReportFunctions.Services;

public enum QueueSubmissionStage
{
    EnsureQueue,
    SendMessage
}

public sealed class QueueSubmissionException : Exception
{
    public QueueSubmissionException(
        string message,
        QueueSubmissionStage stage,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Stage = stage;
    }

    public bool OutcomeIsAmbiguous => Stage == QueueSubmissionStage.SendMessage;

    public QueueSubmissionStage Stage { get; }

    public static QueueSubmissionException From(Exception exception, QueueSubmissionStage stage)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var message = stage == QueueSubmissionStage.SendMessage
            ? "Queue message submission outcome is unresolved."
            : "Queue creation was rejected before the message was sent.";

        return new QueueSubmissionException(message, stage, exception);
    }

    public static QueueSubmissionException FromStatus(int status, QueueSubmissionStage stage) =>
        From(new RequestFailedException(status, "Queue operation failed."), stage);
}
