namespace ReportFunctions.Services;

public sealed class ReportStatusConcurrencyException : InvalidOperationException
{
    public ReportStatusConcurrencyException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}