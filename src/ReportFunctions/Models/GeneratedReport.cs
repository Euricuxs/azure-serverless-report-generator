namespace ReportFunctions.Models;

public sealed record GeneratedReport(
    string FileName,
    string ContentType,
    byte[] Content);
