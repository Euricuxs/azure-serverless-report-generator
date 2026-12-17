using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using ReportFunctions.Security;
using ReportFunctions.Services;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();
builder.UseWhen<JwtAuthenticationMiddleware>(JwtAuthenticationMiddleware.ShouldAuthenticate);

builder.Services.AddSingleton<IValidateOptions<AuthenticationOptions>, AuthenticationOptionsValidator>();
builder.Services
    .AddOptions<AuthenticationOptions>()
    .Bind(builder.Configuration.GetSection(AuthenticationOptions.SectionName))
    .ValidateOnStart();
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

builder.Services.AddSingleton<IValidateOptions<ReportStatusStorageOptions>, ReportStatusStorageOptionsValidator>();
builder.Services
    .AddOptions<ReportStatusStorageOptions>()
    .Bind(builder.Configuration.GetSection(ReportStatusStorageOptions.SectionName))
    .ValidateOnStart();

builder.Services.AddSingleton(serviceProvider =>
{
    var options = serviceProvider.GetRequiredService<IOptions<ReportStatusStorageOptions>>().Value;
    return new TableServiceClient(options.ConnectionString);
});
builder.Services.AddSingleton(serviceProvider =>
{
    var options = serviceProvider.GetRequiredService<IOptions<ReportStatusStorageOptions>>().Value;
    return serviceProvider.GetRequiredService<TableServiceClient>().GetTableClient(options.TableName);
});
builder.Services.AddSingleton<AzureTableReportStatusRepository>();
builder.Services.AddSingleton<IReportStatusRepository>(serviceProvider =>
    serviceProvider.GetRequiredService<AzureTableReportStatusRepository>());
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

builder.Services.AddSingleton<IReportStatusScanner, AzureTableReportStatusScanner>();
builder.Services.AddSingleton<IReportBlobInspector, AzureBlobReportInspector>();
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<IReportReconciliationService, ReportReconciliationService>();

builder.Services.AddSingleton<IReportDataProvider, SalesReportDataProvider>();
builder.Services.AddSingleton<CsvSerializer>();
builder.Services.AddSingleton<IReportCsvGenerator, ReportCsvGenerator>();

builder.Build().Run();
