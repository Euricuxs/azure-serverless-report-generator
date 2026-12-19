using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportFunctions.Services;
using ReportReconciliationTool;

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
        return ReconciliationToolExitCodes.Success;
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
    ReconciliationToolConfiguration.Validate(reportStorageOptions, statusStorageOptions);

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

    var options = ReconciliationToolConfiguration.CreateOptions(
        settings,
        arguments,
        reportStorageOptions.ContainerName);
    var report = await service.ReconcileAsync(options, cancellationSource.Token);

    Console.WriteLine(arguments.Json
        ? ReconciliationToolOutput.RenderJson(report)
        : ReconciliationToolOutput.RenderHumanReadable(report, options));

    return ReconciliationToolExitCodes.ForReport(report);
}
catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
{
    Console.Error.WriteLine("Reconciliation was cancelled.");
    return ReconciliationToolExitCodes.Incomplete;
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"Invalid command-line arguments: {exception.Message}");
    Console.Error.WriteLine(CommandLineOptions.Usage);
    return ReconciliationToolExitCodes.OperationalFailure;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Reconciliation could not run. Failure type: {exception.GetType().Name}.");
    return ReconciliationToolExitCodes.OperationalFailure;
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
    cancellationSource.Dispose();
}

