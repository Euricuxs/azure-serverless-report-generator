using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using NUnit.Framework;
using ReportFunctions.Functions;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class HealthCheckFunctionTests
{
    [Test]
    public void Function_IsRegisteredWithExpectedName()
    {
        var method = typeof(HealthCheckFunction).GetMethod(nameof(HealthCheckFunction.Run));
        var attribute = method?.GetCustomAttribute<FunctionAttribute>();

        Assert.That(attribute, Is.Not.Null);
        Assert.That(attribute!.Name, Is.EqualTo("HealthCheck"));
    }

    [Test]
    public void ResponseMetadata_UsesExpectedApplicationAndRuntime()
    {
        Assert.That(HealthCheckFunction.ApplicationName, Is.EqualTo("AzureServerlessReportGenerator"));
        Assert.That(HealthCheckFunction.Runtime, Is.EqualTo(".NET 10"));
    }
}
