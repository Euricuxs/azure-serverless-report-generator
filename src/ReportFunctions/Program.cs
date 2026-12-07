using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

builder.Services.AddSingleton<IReportDataProvider, SalesReportDataProvider>();
builder.Services.AddSingleton<CsvSerializer>();
builder.Services.AddSingleton<IReportCsvGenerator, ReportCsvGenerator>();

builder.Build().Run();
