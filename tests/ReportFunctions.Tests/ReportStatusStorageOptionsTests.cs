using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using ReportFunctions.Configuration;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportStatusStorageOptionsTests
{
    [Test]
    public void Validate_WithValidOptions_ReturnsNoErrors()
    {
        var errors = ReportStatusStorageOptions.Validate(new ReportStatusStorageOptions
        {
            ConnectionString = "UseDevelopmentStorage=true",
            TableName = "reportstatuses"
        });

        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Validate_WithMissingConnectionString_ReturnsSpecificErrorWithoutSecrets()
    {
        var errors = ReportStatusStorageOptions.Validate(new ReportStatusStorageOptions
        {
            ConnectionString = "",
            TableName = "reportstatuses"
        });

        Assert.Multiple(() =>
        {
            Assert.That(errors, Does.Contain("ReportStatusStorage connection string is required."));
            Assert.That(string.Join(" ", errors), Does.Not.Contain("UseDevelopmentStorage"));
        });
    }

    [Test]
    public void Validate_WithMissingTableName_ReturnsSpecificError()
    {
        var errors = ReportStatusStorageOptions.Validate(new ReportStatusStorageOptions
        {
            ConnectionString = "secret-connection-string",
            TableName = ""
        });

        Assert.Multiple(() =>
        {
            Assert.That(errors, Does.Contain("ReportStatusStorage table name is required."));
            Assert.That(string.Join(" ", errors), Does.Not.Contain("secret-connection-string"));
        });
    }

    [TestCase("ab")]
    [TestCase("1reportstatuses")]
    [TestCase("report_statuses")]
    [TestCase("report-statuses")]
    public void Validate_WithInvalidTableName_ReturnsSpecificError(string tableName)
    {
        var errors = ReportStatusStorageOptions.Validate(new ReportStatusStorageOptions
        {
            ConnectionString = "UseDevelopmentStorage=true",
            TableName = tableName
        });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.Contain("table name must be 3-63 characters"));
    }

    [Test]
    public void Validate_WithTableNameLongerThan63Characters_ReturnsSpecificError()
    {
        var errors = ReportStatusStorageOptions.Validate(new ReportStatusStorageOptions
        {
            ConnectionString = "UseDevelopmentStorage=true",
            TableName = new string('a', 64)
        });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.Contain("table name must be 3-63 characters"));
    }

    [Test]
    public void Validator_Validate_ReturnsFailureWithoutExposingConnectionString()
    {
        var validator = new ReportStatusStorageOptionsValidator();
        var options = new ReportStatusStorageOptions
        {
            ConnectionString = "secret-connection-string",
            TableName = "_invalid"
        };

        var result = validator.Validate(Options.DefaultName, options);

        Assert.Multiple(() =>
        {
            Assert.That(result.Failed, Is.True);
            Assert.That(string.Join(" ", result.Failures ?? Array.Empty<string>()), Does.Not.Contain(options.ConnectionString));
            Assert.That(string.Join(" ", result.Failures ?? Array.Empty<string>()), Does.Contain("table name"));
        });
    }

    [Test]
    public void OptionsPipeline_WithInvalidOptionsThrowsOptionsValidationException()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<ReportStatusStorageOptions>, ReportStatusStorageOptionsValidator>();
        services
            .AddOptions<ReportStatusStorageOptions>()
            .ValidateOnStart()
            .Configure(options =>
            {
                options.ConnectionString = "secret-connection-string";
                options.TableName = "invalid_name";
            });

        using var provider = services.BuildServiceProvider();
        var exception = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<ReportStatusStorageOptions>>().Value);

        Assert.Multiple(() =>
        {
            Assert.That(exception, Is.Not.Null);
            Assert.That(string.Join(" ", exception!.Failures), Does.Not.Contain("secret-connection-string"));
            Assert.That(string.Join(" ", exception.Failures), Does.Contain("table name"));
        });
    }
}
