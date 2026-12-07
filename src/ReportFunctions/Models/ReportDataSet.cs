namespace ReportFunctions.Models;

public sealed class ReportDataSet
{
    public ReportDataSet(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);

        Headers = headers.ToArray();
        Rows = rows.Select(row =>
        {
            ArgumentNullException.ThrowIfNull(row);
            return (IReadOnlyList<string?>)row.ToArray();
        }).ToArray();
    }

    public IReadOnlyList<string> Headers { get; }

    public IReadOnlyList<IReadOnlyList<string?>> Rows { get; }
}
