using System.Text.Json;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportReconciliationTool;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportReconciliationToolTests
{
    [Test]
    public void CommandLineOptions_ParseSupportedArgumentsAndDefaultThreshold()
    {
        var empty = CommandLineOptions.Parse([]);
        var help = CommandLineOptions.Parse(["--help"]);
        var shortHelp = CommandLineOptions.Parse(["-h"]);
        var options = CommandLineOptions.Parse(["--json", "--pending-age-minutes", "2.5"]);

        Assert.Multiple(() =>
        {
            Assert.That(empty.Json, Is.False);
            Assert.That(empty.ShowHelp, Is.False);
            Assert.That(empty.PendingAgeThreshold, Is.Null);
            Assert.That(help.ShowHelp, Is.True);
            Assert.That(shortHelp.ShowHelp, Is.True);
            Assert.That(options.Json, Is.True);
            Assert.That(options.PendingAgeThreshold, Is.EqualTo(TimeSpan.FromMinutes(2.5)));
        });
    }

    [TestCase("--pending-age-minutes")]
    [TestCase("--pending-age-minutes", "0")]
    [TestCase("--pending-age-minutes", "-1")]
    [TestCase("--pending-age-minutes", "not-a-number")]
    public void CommandLineOptions_RejectsInvalidThreshold(string first, string? second = null)
    {
        var args = second is null ? [first] : new[] { first, second };

        Assert.Throws<ArgumentException>(() => CommandLineOptions.Parse(args));
    }

    [Test]
    public void CommandLineOptions_RejectsUnknownArguments()
    {
        var exception = Assert.Throws<ArgumentException>(() => CommandLineOptions.Parse(["--unknown"]));

        Assert.That(exception!.Message, Does.Contain("unsupported"));
    }

    [Test]
    public void ReconciliationToolConfiguration_UsesEnvironmentBeforeLocalSettings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"report-tool-settings-{Guid.NewGuid():N}.json");
        var variable = "Reconciliation__PendingAgeThresholdMinutes";
        var original = Environment.GetEnvironmentVariable(variable);

        try
        {
            File.WriteAllText(path, "{\"Values\":{\"Reconciliation__PendingAgeThresholdMinutes\":\"5\"}}");
            Environment.SetEnvironmentVariable(variable, "30");
            var settings = LocalSettings.LoadFromFile(path);

            Assert.That(settings.Get(variable), Is.EqualTo("30"));
            Assert.That(
                ReconciliationToolConfiguration.ReadPendingAgeThreshold(settings),
                Is.EqualTo(TimeSpan.FromMinutes(30)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
            File.Delete(path);
        }
    }

    [Test]
    public void ReconciliationToolConfiguration_UsesDefaultForMissingOrInvalidThreshold()
    {
        var missing = LocalSettings.LoadFromFile(null);
        var path = Path.Combine(Path.GetTempPath(), $"report-tool-settings-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(path, "{\"Values\":{\"Reconciliation__PendingAgeThresholdMinutes\":\"invalid\"}}");
            var invalid = LocalSettings.LoadFromFile(path);

            Assert.Multiple(() =>
            {
                Assert.That(
                    ReconciliationToolConfiguration.ReadPendingAgeThreshold(missing),
                    Is.EqualTo(TimeSpan.FromMinutes(ReconciliationOptions.DefaultPendingAgeMinutes)));
                Assert.That(
                    ReconciliationToolConfiguration.ReadPendingAgeThreshold(invalid),
                    Is.EqualTo(TimeSpan.FromMinutes(ReconciliationOptions.DefaultPendingAgeMinutes)));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void ReconciliationToolOutput_RendersHumanReadableCompleteAndIncompleteReports()
    {
        var complete = CreateReport(true, []);
        var findings = new[]
        {
            new ReconciliationFinding
            {
                Kind = ReconciliationFindingKind.PendingMayBeStuck,
                Severity = ReconciliationFindingSeverity.Warning,
                Description = "The report is older than the threshold.",
                ReportJobId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            }
        };
        var incomplete = CreateReport(false, findings);
        var options = new ReconciliationOptions
        {
            ExpectedContainerName = "reports",
            PendingAgeThreshold = TimeSpan.FromMinutes(15)
        };

        var completeText = ReconciliationToolOutput.RenderHumanReadable(complete, options);
        var incompleteText = ReconciliationToolOutput.RenderHumanReadable(incomplete, options);

        Assert.Multiple(() =>
        {
            Assert.That(completeText, Does.Contain("Table scan: complete"));
            Assert.That(completeText, Does.Contain("Blob scan: complete"));
            Assert.That(completeText, Does.Contain("Findings: 0"));
            Assert.That(completeText, Does.Contain("no repair was performed"));
            Assert.That(incompleteText, Does.Contain("Findings: 1"));
            Assert.That(incompleteText, Does.Contain("PendingMayBeStuck"));
            Assert.That(incompleteText, Does.Contain("incomplete scan"));
            Assert.That(incompleteText, Does.Not.Contain("UseDevelopmentStorage=true"));
            Assert.That(incompleteText, Does.Not.Contain("signing-key"));
        });
    }

    [Test]
    public void ReconciliationToolOutput_RendersValidJsonWithStringEnumsAndNoConfigurationValues()
    {
        var report = CreateReport(true, new[]
        {
            new ReconciliationFinding
            {
                Kind = ReconciliationFindingKind.UnknownBlobName,
                Severity = ReconciliationFindingSeverity.Warning,
                Description = "An unknown Blob name was observed."
            }
        });

        var json = ReconciliationToolOutput.RenderJson(report);
        using var document = JsonDocument.Parse(json);

        Assert.Multiple(() =>
        {
            Assert.That(document.RootElement.GetProperty("TableScanComplete").GetBoolean(), Is.True);
            Assert.That(document.RootElement.GetProperty("Findings")[0].GetProperty("Kind").GetString(), Is.EqualTo("UnknownBlobName"));
            Assert.That(json, Does.Not.Contain("UseDevelopmentStorage=true"));
            Assert.That(json, Does.Not.Contain("signing-key"));
        });
    }

    [Test]
    public void ReconciliationToolExitCodes_MapCompleteIncompleteCancellationAndFailures()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReconciliationToolExitCodes.ForReport(CreateReport(true, [CreateFinding()])), Is.EqualTo(0));
            Assert.That(ReconciliationToolExitCodes.ForReport(CreateReport(false, [])), Is.EqualTo(2));
            Assert.That(ReconciliationToolExitCodes.Incomplete, Is.EqualTo(2));
            Assert.That(ReconciliationToolExitCodes.OperationalFailure, Is.EqualTo(1));
            Assert.That(ReconciliationToolExitCodes.Success, Is.EqualTo(0));
        });
    }

    private static ReconciliationReport CreateReport(bool complete, IReadOnlyList<ReconciliationFinding> findings) =>
        new(
            new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 18, 12, 0, 1, TimeSpan.Zero),
            complete,
            complete,
            findings);

    private static ReconciliationFinding CreateFinding() => new()
    {
        Kind = ReconciliationFindingKind.UnknownBlobName,
        Severity = ReconciliationFindingSeverity.Warning,
        Description = "test finding"
    };
}
