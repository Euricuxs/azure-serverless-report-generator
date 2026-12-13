using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace ReportFunctions.Functions;

public sealed class HealthCheckFunction
{
    public const string FunctionName = "HealthCheck";
    public const string ApplicationName = "AzureServerlessReportGenerator";
    public const string Runtime = ".NET 10";

    [Function(FunctionName)]
    public IActionResult Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequest request)
    {
        return new OkObjectResult(new
        {
            status = "Healthy",
            application = ApplicationName,
            runtime = Runtime
        });
    }
}
