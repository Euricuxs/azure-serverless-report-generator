using Azure.Storage.Blobs;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using ReportFunctions.Services;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

builder.Services.AddSingleton<IReportJobQueue>(serviceProvider =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var connectionString = configuration["AzureWebJobsStorage"];

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException("AzureWebJobsStorage configuration is required.");
    }

    return new AzureQueueReportJobQueue(connectionString);
});

builder.Services.AddSingleton<IValidateOptions<ReportStorageOptions>, ReportStorageOptionsValidator>();
builder.Services
    .AddOptions<ReportStorageOptions>()
    .Bind(builder.Configuration.GetSection(ReportStorageOptions.SectionName))
    .ValidateOnStart();

builder.Services.AddSingleton(serviceProvider =>
{
    var options = serviceProvider.GetRequiredService<IOptions<ReportStorageOptions>>().Value;
    return new BlobServiceClient(options.ConnectionString);
});
builder.Services.AddSingleton<AzureBlobReportStorage>();
builder.Services.AddSingleton<IReportStorage>(serviceProvider =>
    serviceProvider.GetRequiredService<AzureBlobReportStorage>());

builder.Services.AddSingleton<IReportDataProvider, SalesReportDataProvider>();
builder.Services.AddSingleton<CsvSerializer>();
builder.Services.AddSingleton<IReportCsvGenerator, ReportCsvGenerator>();

builder.Build().Run();
