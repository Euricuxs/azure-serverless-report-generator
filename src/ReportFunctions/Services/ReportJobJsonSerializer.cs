using System.Text.Json;
using System.Text.Json.Serialization;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public static class ReportJobJsonSerializer
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(ReportJob reportJob)
    {
        ArgumentNullException.ThrowIfNull(reportJob);
        return JsonSerializer.Serialize(reportJob, SerializerOptions);
    }

    public static ReportJob Deserialize(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            throw new JsonException("The queue message is empty.");
        }

        return JsonSerializer.Deserialize<ReportJob>(message, SerializerOptions)
            ?? throw new JsonException("The queue message did not contain a report job.");
    }
}
