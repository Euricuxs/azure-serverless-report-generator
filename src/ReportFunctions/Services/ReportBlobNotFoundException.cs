namespace ReportFunctions.Services;

public sealed class ReportBlobNotFoundException : InvalidOperationException
{
    public ReportBlobNotFoundException()
        : base("The requested report file was not found.")
    {
    }
}