using System.Text;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class CsvSerializer
{
    private static readonly Encoding Utf8WithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public byte[] Serialize(
        ReportDataSet dataSet,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSet);
        cancellationToken.ThrowIfCancellationRequested();

        var headerCount = dataSet.Headers.Count;
        var builder = new StringBuilder();

        AppendRecord(
            builder,
            dataSet.Headers,
            headerCount,
            cancellationToken);

        foreach (var row in dataSet.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendRecord(builder, row, headerCount, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Utf8WithoutBom.GetBytes(builder.ToString());
    }

    private static void AppendRecord(
        StringBuilder builder,
        IReadOnlyList<string?> fields,
        int expectedFieldCount,
        CancellationToken cancellationToken)
    {
        if (fields.Count != expectedFieldCount)
        {
            throw new InvalidDataException(
                $"CSV row contains {fields.Count} fields, but the header contains {expectedFieldCount} fields.");
        }

        for (var index = 0; index < fields.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (index > 0)
            {
                builder.Append(',');
            }

            AppendEscapedField(builder, fields[index]);
        }

        builder.Append("\r\n");
    }

    private static void AppendEscapedField(StringBuilder builder, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            if (value is null)
            {
                return;
            }

            return;
        }

        var requiresQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;

        if (!requiresQuotes)
        {
            builder.Append(value);
            return;
        }

        builder.Append('"');
        foreach (var character in value)
        {
            if (character == '"')
            {
                builder.Append("\"\"");
            }
            else
            {
                builder.Append(character);
            }
        }

        builder.Append('"');
    }
}
