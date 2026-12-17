using System.Text.Json.Serialization;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportFunctions.Services;

var cancellationSource = new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellationSource.Cancel();
};
Console.CancelKeyPress += cancelHandler;

try
{
    var arguments = CommandLineOptions.Parse(args);
    if (arguments.ShowHelp)
    {
        Console.WriteLine(CommandLineOptions.Usage);
        return 0;
    }

    var settings = LocalSettings.Load();
    var storageConnectionString = settings.Get("ReportStorage__ConnectionString")
        ?? settings.Get("AzureWebJobsStorage")
        ?? "UseDevelopmentStorage=true";
    var statusConnectionString = settings.Get("ReportStatusStorage__ConnectionString")
        ?? storageConnectionString;
    var containerName = settings.Get("ReportStorage__ContainerName") ?? "reports";
    var tableName = settings.Get("ReportStatusStorage__TableName") ?? "reportstatuses";

    var reportStorageOptions = new ReportStorageOptions
    {
        ConnectionString = storageConnectionString,
        ContainerName = containerName
    };
    var statusStorageOptions = new ReportStatusStorageOptions
    {
        ConnectionString = statusConnectionString,
        TableName = tableName
    };
    Validate(reportStorageOptions, statusStorageOptions);

    var statusScanner = new AzureTableReportStatusScanner(
        new TableClient(statusStorageOptions.ConnectionString, statusStorageOptions.TableName),
        Options.Create(statusStorageOptions));
    var blobInspector = new AzureBlobReportInspector(
        new BlobServiceClient(reportStorageOptions.ConnectionString),
        Options.Create(reportStorageOptions));
    var service = new ReportReconciliationService(
        statusScanner,
        blobInspector,
        TimeProvider.System,
        NullLogger<ReportReconciliationService>.Instance);

    var options = new ReconciliationOptions
    {
        ExpectedContainerName = reportStorageOptions.ContainerName,
        PendingAgeThreshold = arguments.PendingAgeThreshold ?? ReadPendingAgeThreshold(settings)
    };
    var report = await service.ReconcileAsync(options, cancellationSource.Token);

    if (arguments.Json)
    {
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        }));
    }
    else
    {
        PrintHumanReadable(report, options);
    }

    return report.IsComplete ? 0 : 2;
}
catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
{
    Console.Error.WriteLine("Reconciliation was cancelled.");
    return 2;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Reconciliation could not run. Failure type: {exception.GetType().Name}.");
    return 1;
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
    cancellationSource.Dispose();
}

static void Validate(ReportStorageOptions reportStorageOptions, ReportStatusStorageOptions statusStorageOptions)
{
    var errors = ReportStorageOptions.Validate(reportStorageOptions)
        .Concat(ReportStatusStorageOptions.Validate(statusStorageOptions))
        .ToArray();
    if (errors.Length > 0)
    {
        throw new InvalidOperationException("Local storage configuration is invalid.");
    }
}

static TimeSpan ReadPendingAgeThreshold(LocalSettings settings)
{
    var value = settings.Get("Reconciliation__PendingAgeThresholdMinutes");
    if (value is not null && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) && minutes > 0)
    {
        return TimeSpan.FromMinutes(minutes);
    }

    return TimeSpan.FromMinutes(ReconciliationOptions.DefaultPendingAgeMinutes);
}

static void PrintHumanReadable(ReconciliationReport report, ReconciliationOptions options)
{
    Console.WriteLine("Report reconciliation");
    Console.WriteLine($"Started: {report.StartedAt:O}");
    Console.WriteLine($"Completed: {report.CompletedAt:O}");
    Console.WriteLine($"Table scan: {(report.TableScanComplete ? "complete" : "incomplete")}");
    Console.WriteLine($"Blob scan: {(report.BlobScanComplete ? "complete" : "incomplete")}");
    Console.WriteLine($"Pending threshold: {options.PendingAgeThreshold}");
    Console.WriteLine($"Findings: {report.Findings.Count}");

    foreach (var finding in report.Findings)
    {
        var reportId = finding.ReportJobId?.ToString() ?? "n/a";
        Console.WriteLine($"- [{finding.Severity}] {finding.Kind} report={reportId}: {finding.Description}");
    }

    Console.WriteLine(report.IsComplete
        ? "Result: complete scan. Findings are informational and no repair was performed."
        : "Result: incomplete scan. Findings requiring unavailable storage data were suppressed; rerun after resolving the inspection failure.");
}

internal sealed class CommandLineOptions
{
    public const string Usage = "Usage: dotnet run --project src/ReportReconciliationTool [--json] [--pending-age-minutes <positive-number>]";

    public bool Json { get; private init; }

    public bool ShowHelp { get; private init; }

    public TimeSpan? PendingAgeThreshold { get; private init; }

    public static CommandLineOptions Parse(string[] args)
    {
        var json = false;
        var help = false;
        TimeSpan? threshold = null;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--json":
                    json = true;
                    break;
                case "--help":
                case "-h":
                    help = true;
                    break;
                case "--pending-age-minutes":
                    if (index + 1 >= args.Length ||
                        !double.TryParse(args[++index], NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) ||
                        minutes <= 0)
                    {
                        throw new ArgumentException("The pending age threshold must be a positive number of minutes.");
                    }

                    threshold = TimeSpan.FromMinutes(minutes);
                    break;
                default:
                    throw new ArgumentException("An unsupported command-line option was provided.");
            }
        }

        return new CommandLineOptions
        {
            Json = json,
            ShowHelp = help,
            PendingAgeThreshold = threshold
        };
    }
}

internal sealed class LocalSettings
{
    private readonly IReadOnlyDictionary<string, string> values;

    private LocalSettings(IReadOnlyDictionary<string, string> values) => this.values = values;

    public string? Get(string key) =>
        Environment.GetEnvironmentVariable(key) ??
        (values.TryGetValue(key, out var value) ? value : null);

    public static LocalSettings Load()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = FindLocalSettingsPath();
        if (path is null)
        {
            return new LocalSettings(values);
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("Values", out var valuesElement) ||
            valuesElement.ValueKind != JsonValueKind.Object)
        {
            return new LocalSettings(values);
        }

        foreach (var property in valuesElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } value)
            {
                values[property.Name] = value;
            }
        }

        return new LocalSettings(values);
    }

    private static string? FindLocalSettingsPath()
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "ReportFunctions", "local.settings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }
}

