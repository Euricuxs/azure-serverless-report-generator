using System.Globalization;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class SalesReportDataProvider : IReportDataProvider
{
    private static readonly string[] Headers =
    [
        "OrderId",
        "OrderDate",
        "Customer",
        "Product",
        "Quantity",
        "UnitPrice",
        "Total"
    ];

    public string ReportType => "Sales";

    public Task<ReportDataSet> GetDataAsync(
        ReportJob reportJob,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reportJob);
        cancellationToken.ThrowIfCancellationRequested();

        var rows = new IReadOnlyList<string?>[]
        {
            new string?[]
            {
                "SO-1001",
                new DateOnly(2026, 1, 15).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "Café, Inc.",
                "Widget \"Pro\"\r\nEdition",
                2.ToString(CultureInfo.InvariantCulture),
                19.95m.ToString("0.00", CultureInfo.InvariantCulture),
                39.90m.ToString("0.00", CultureInfo.InvariantCulture)
            },
            new string?[]
            {
                "SO-1002",
                new DateOnly(2026, 2, 3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "Northwind Traders",
                "Service Plan",
                1.ToString(CultureInfo.InvariantCulture),
                125.50m.ToString("0.00", CultureInfo.InvariantCulture),
                125.50m.ToString("0.00", CultureInfo.InvariantCulture)
            }
        };

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ReportDataSet(Headers, rows));
    }
}
