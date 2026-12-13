using System.Text.Json.Serialization;

namespace ReportFunctions.Models;

public sealed class ReportStatusResponse
{
    public Guid Id { get; init; }

    public string ReportType { get; init; } = string.Empty;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ReportStatus Status { get; init; }

    public string? FileName { get; init; }

    public string? ContentType { get; init; }

    public long? ContentLength { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public string? FailureCode { get; init; }
}