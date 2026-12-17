using Azure.Data.Tables;
using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using ReportFunctions.Logging;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class AzureTableReportStatusScanner : IReportStatusScanner
{
    private readonly TableClient tableClient;

    public AzureTableReportStatusScanner(
        TableClient tableClient,
        IOptions<ReportStatusStorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(tableClient);
        ArgumentNullException.ThrowIfNull(options);
        var errors = ReportStatusStorageOptions.Validate(options.Value);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }

        this.tableClient = tableClient;
    }

    public async Task<ReportStatusScanResult> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        var records = new List<ReportStatusRecord>();
        var findings = new List<ReconciliationFinding>();

        try
        {
            await foreach (var entity in tableClient.QueryAsync<TableEntity>(
                filter: $"PartitionKey eq '{AzureTableReportStatusRepository.PartitionKeyValue}'",
                cancellationToken: cancellationToken))
            {
                try
                {
                    records.Add(ReportStatusEntityReader.FromEntity(entity));
                }
                catch (Exception exception) when (IsMalformedEntity(exception))
                {
                    findings.Add(new ReconciliationFinding
                    {
                        Kind = ReconciliationFindingKind.StatusRecordUnreadable,
                        Severity = ReconciliationFindingSeverity.Error,
                        Description = "A report status record could not be read and was excluded from classification."
                    });
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ReportStatusScanResult(
                records,
                findings,
                false,
                CreateFailure(exception, "TableStatusEnumeration"));
        }

        return new ReportStatusScanResult(records, findings, findings.All(item => item.Kind != ReconciliationFindingKind.StatusRecordUnreadable), null);
    }

    private static bool IsMalformedEntity(Exception exception) =>
        exception is InvalidDataException or FormatException or ArgumentException or InvalidOperationException;

    private static ReconciliationScanFailure CreateFailure(Exception exception, string operation)
    {
        var metadata = ReportLog.DescribeException(exception);
        return new ReconciliationScanFailure(
            operation,
            "StorageInspection",
            metadata.ExceptionType,
            metadata.StatusCode,
            metadata.ErrorCode);
    }
}
