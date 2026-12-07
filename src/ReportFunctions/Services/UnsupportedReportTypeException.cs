namespace ReportFunctions.Services;

public sealed class UnsupportedReportTypeException : InvalidOperationException
{
    public UnsupportedReportTypeException(string reportType)
        : base($"Report type '{reportType}' is not supported.")
    {
        ReportType = reportType;
    }

    public string ReportType { get; }
}
