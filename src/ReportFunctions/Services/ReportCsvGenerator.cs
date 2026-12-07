using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class ReportCsvGenerator : IReportCsvGenerator
{
    public const string CsvContentType = "text/csv; charset=utf-8";

    private readonly IReadOnlyDictionary<string, IReportDataProvider> providers;
    private readonly CsvSerializer csvSerializer;

    public ReportCsvGenerator(
        IEnumerable<IReportDataProvider> providers,
        CsvSerializer csvSerializer)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(csvSerializer);

        var providerMap = new Dictionary<string, IReportDataProvider>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            var reportType = provider.ReportType?.Trim();

            if (string.IsNullOrWhiteSpace(reportType))
            {
                throw new InvalidOperationException("Report data providers must declare a report type.");
            }

            if (!providerMap.TryAdd(reportType, provider))
            {
                throw new InvalidOperationException($"Multiple report data providers are registered for '{reportType}'.");
            }
        }

        this.providers = providerMap;
        this.csvSerializer = csvSerializer;
    }

    public async Task<GeneratedReport> GenerateAsync(
        ReportJob reportJob,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reportJob);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedReportType = reportJob.ReportType?.Trim() ?? string.Empty;

        if (!providers.TryGetValue(normalizedReportType, out var provider))
        {
            throw new UnsupportedReportTypeException(normalizedReportType);
        }

        var normalizedJob = string.Equals(reportJob.ReportType, normalizedReportType, StringComparison.Ordinal)
            ? reportJob
            : new ReportJob
            {
                Id = reportJob.Id,
                ReportType = normalizedReportType,
                Status = reportJob.Status,
                CreatedAt = reportJob.CreatedAt,
                CompletedAt = reportJob.CompletedAt
            };

        cancellationToken.ThrowIfCancellationRequested();
        var dataSet = await provider.GetDataAsync(normalizedJob, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var content = csvSerializer.Serialize(dataSet, cancellationToken);

        return new GeneratedReport(
            $"report-{reportJob.Id:N}.csv",
            CsvContentType,
            content);
    }
}
