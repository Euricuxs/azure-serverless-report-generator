using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReportFunctions.Configuration;
using ReportFunctions.Models;

namespace ReportReconciliationTool;

internal static class ReconciliationToolOutput
{
    public static string RenderJson(ReconciliationReport report) =>
        JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        });

    public static string RenderHumanReadable(ReconciliationReport report, ReconciliationOptions options)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        writer.WriteLine("Report reconciliation");
        writer.WriteLine($"Started: {report.StartedAt:O}");
        writer.WriteLine($"Completed: {report.CompletedAt:O}");
        writer.WriteLine($"Table scan: {(report.TableScanComplete ? "complete" : "incomplete")}");
        writer.WriteLine($"Blob scan: {(report.BlobScanComplete ? "complete" : "incomplete")}");
        writer.WriteLine($"Pending threshold: {options.PendingAgeThreshold}");
        writer.WriteLine($"Findings: {report.Findings.Count}");

        foreach (var finding in report.Findings)
        {
            var reportId = finding.ReportJobId?.ToString() ?? "n/a";
            writer.WriteLine($"- [{finding.Severity}] {finding.Kind} report={reportId}: {finding.Description}");
        }

        writer.WriteLine(report.IsComplete
            ? "Result: complete scan. Findings are informational and no repair was performed."
            : "Result: incomplete scan. Findings requiring unavailable storage data were suppressed; rerun after resolving the inspection failure.");

        return writer.ToString().TrimEnd('\r', '\n');
    }
}
