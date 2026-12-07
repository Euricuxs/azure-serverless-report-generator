using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class CsvSerializerTests
{
    private readonly CsvSerializer serializer = new();

    [Test]
    public void Serialize_WritesHeaderAndRowsWithCrLf()
    {
        var dataSet = new ReportDataSet(
            ["Name", "Amount"],
            [
                new string?[] { "Alice", "12.50" },
                new string?[] { "Bob", "3.00" }
            ]);

        var csv = Decode(serializer.Serialize(dataSet));

        Assert.That(csv, Is.EqualTo("Name,Amount\r\nAlice,12.50\r\nBob,3.00\r\n"));
    }

    [Test]
    public void Serialize_EmptyDataSetWritesHeadersOnly()
    {
        var dataSet = new ReportDataSet(["Name", "Amount"], []);

        Assert.That(Decode(serializer.Serialize(dataSet)), Is.EqualTo("Name,Amount\r\n"));
    }

    [Test]
    public void Serialize_EscapesCommasQuotesAndLineBreaks()
    {
        var dataSet = new ReportDataSet(
            ["Value"],
            [new string?[] { "comma, quote \" and\r\nline" }]);

        Assert.That(
            Decode(serializer.Serialize(dataSet)),
            Is.EqualTo("Value\r\n\"comma, quote \"\" and\r\nline\"\r\n"));
    }

    [Test]
    public void Serialize_QuotesFieldContainingOnlyCarriageReturn()
    {
        var dataSet = new ReportDataSet(["Value"], [new string?[] { "\r" }]);
        var expected = "Value\r\n\"\r\"\r\n";

        Assert.That(serializer.Serialize(dataSet), Is.EqualTo(Encoding.UTF8.GetBytes(expected)));
    }

    [Test]
    public void Serialize_QuotesFieldContainingOnlyLineFeed()
    {
        var dataSet = new ReportDataSet(["Value"], [new string?[] { "\n" }]);
        var expected = "Value\r\n\"\n\"\r\n";

        Assert.That(serializer.Serialize(dataSet), Is.EqualTo(Encoding.UTF8.GetBytes(expected)));
    }

    [Test]
    public void Serialize_WritesNullAndEmptyStringAsEmptyFields()
    {
        var dataSet = new ReportDataSet(
            ["NullValue", "EmptyValue"],
            [new string?[] { null, string.Empty }]);
        var expected = "NullValue,EmptyValue\r\n,\r\n";

        Assert.That(serializer.Serialize(dataSet), Is.EqualTo(Encoding.UTF8.GetBytes(expected)));
    }

    [Test]
    public void Serialize_QuotesEveryFieldInAQuotedRow()
    {
        var dataSet = new ReportDataSet(
            ["First", "Second", "Third", "Fourth"],
            [new string?[] { "a,b", "a\"b", "a\rb", "a\nb" }]);
        var expected = "First,Second,Third,Fourth\r\n\"a,b\",\"a\"\"b\",\"a\rb\",\"a\nb\"\r\n";

        Assert.That(serializer.Serialize(dataSet), Is.EqualTo(Encoding.UTF8.GetBytes(expected)));
    }

    [Test]
    public void Serialize_PreservesEmbeddedCrLfInsideOneQuotedField()
    {
        var dataSet = new ReportDataSet(
            ["Description", "Status"],
            [new string?[] { "before\r\ninside\nafter", "Ready" }]);
        var expected = "Description,Status\r\n\"before\r\ninside\nafter\",Ready\r\n";

        Assert.That(serializer.Serialize(dataSet), Is.EqualTo(Encoding.UTF8.GetBytes(expected)));
    }
    [Test]
    public void Serialize_PreservesUnicodeAndEmitsUtf8WithoutBom()
    {
        var bytes = serializer.Serialize(new ReportDataSet(["Customer"], [new string?[] { "Café" }]));

        Assert.That(bytes.Take(3), Is.Not.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.That(Decode(bytes), Is.EqualTo("Customer\r\nCafé\r\n"));
    }

    [Test]
    public void Serialize_WritesNullAsEmptyField()
    {
        var dataSet = new ReportDataSet(["First", "Second"], [new string?[] { null, "value" }]);

        Assert.That(Decode(serializer.Serialize(dataSet)), Is.EqualTo("First,Second\r\n,value\r\n"));
    }

    [Test]
    public void Serialize_RejectsMismatchedColumnCount()
    {
        var dataSet = new ReportDataSet(["First", "Second"], [new string?[] { "only one" }]);

        var exception = Assert.Throws<InvalidDataException>(() => serializer.Serialize(dataSet));

        Assert.That(exception!.Message, Does.Contain("1 fields"));
    }

    [Test]
    public void Serialize_UsesInvariantValuesProvidedByTheDataset()
    {
        var dataSet = new ReportDataSet(
            ["Date", "Amount"],
            [new string?[] { "2026-01-15", "1234.50" }]);

        using var cultureScope = new CultureScope("de-DE");

        Assert.That(
            Decode(serializer.Serialize(dataSet)),
            Is.EqualTo("Date,Amount\r\n2026-01-15,1234.50\r\n"));
    }

    [Test]
    public void Serialize_WhenCancelled_Throws()
    {
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            serializer.Serialize(new ReportDataSet(["Value"], []), cancellationSource.Token));
    }

    private static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}

[TestFixture]
public sealed class SalesReportDataProviderTests
{
    [Test]
    public async Task GetDataAsync_ReturnsCanonicalTypeAndExpectedHeaders()
    {
        var provider = new SalesReportDataProvider();
        var data = await provider.GetDataAsync(CreateJob());

        Assert.Multiple(() =>
        {
            Assert.That(provider.ReportType, Is.EqualTo("Sales"));
            Assert.That(data.Headers, Is.EqualTo(new[] { "OrderId", "OrderDate", "Customer", "Product", "Quantity", "UnitPrice", "Total" }));
            Assert.That(data.Rows, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task GetDataAsync_IsDeterministicAndContainsRequiredSpecialValues()
    {
        var provider = new SalesReportDataProvider();
        var first = await provider.GetDataAsync(CreateJob());
        var second = await provider.GetDataAsync(CreateJob());

        Assert.That(first.Rows, Is.EqualTo(second.Rows));
        Assert.That(first.Rows.SelectMany(row => row), Does.Contain("Café, Inc."));
        Assert.That(first.Rows.SelectMany(row => row), Does.Contain("Widget \"Pro\"\r\nEdition"));
        Assert.That(first.Rows.SelectMany(row => row), Does.Contain("19.95"));
    }

    [Test]
    public async Task GetDataAsync_UsesInvariantDateAndDecimalFormattingUnderGermanCulture()
    {
        var originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        var originalUICulture = System.Globalization.CultureInfo.CurrentUICulture;

        try
        {
            var germanCulture = new System.Globalization.CultureInfo("de-DE");
            System.Globalization.CultureInfo.CurrentCulture = germanCulture;
            System.Globalization.CultureInfo.CurrentUICulture = germanCulture;

            var provider = new SalesReportDataProvider();
            var data = await provider.GetDataAsync(CreateJob());
            var firstRow = data.Rows[0];

            Assert.Multiple(() =>
            {
                Assert.That(firstRow[1], Is.EqualTo("2026-01-15"));
                Assert.That(firstRow[5], Is.EqualTo("19.95"));
                Assert.That(firstRow[6], Is.EqualTo("39.90"));
            });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = originalCulture;
            System.Globalization.CultureInfo.CurrentUICulture = originalUICulture;
        }
    }
    [Test]
    public void GetDataAsync_WhenCancelled_Throws()
    {
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();
        var provider = new SalesReportDataProvider();

        Assert.ThrowsAsync<OperationCanceledException>(() =>
            provider.GetDataAsync(CreateJob(), cancellationSource.Token));
    }

    private static ReportJob CreateJob() => new()
    {
        Id = Guid.NewGuid(),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)
    };
}

[TestFixture]
public sealed class ReportCsvGeneratorTests
{
    [Test]
    public async Task GenerateAsync_ResolvesSalesCaseInsensitivelyAndTrimsType()
    {
        var generator = CreateGenerator();
        var job = CreateJob("  sAlEs  ");

        var result = await generator.GenerateAsync(job);

        Assert.Multiple(() =>
        {
            Assert.That(result.FileName, Is.EqualTo($"report-{job.Id:N}.csv"));
            Assert.That(result.ContentType, Is.EqualTo(ReportCsvGenerator.CsvContentType));
            Assert.That(Encoding.UTF8.GetString(result.Content), Does.StartWith("OrderId,OrderDate,Customer,Product,Quantity,UnitPrice,Total\r\n"));
        });
    }

    [Test]
    public void GenerateAsync_UnsupportedTypeThrows()
    {
        var generator = CreateGenerator();

        var exception = Assert.ThrowsAsync<UnsupportedReportTypeException>(() =>
            generator.GenerateAsync(CreateJob("Inventory")));

        Assert.That(exception!.ReportType, Is.EqualTo("Inventory"));
    }

    [Test]
    public async Task GenerateAsync_IsDeterministic()
    {
        var generator = CreateGenerator();
        var job = CreateJob("Sales");

        var first = await generator.GenerateAsync(job);
        var second = await generator.GenerateAsync(job);

        Assert.That(first.Content, Is.EqualTo(second.Content));
        Assert.That(first.FileName, Is.EqualTo(second.FileName));
    }

    [Test]
    public void GenerateAsync_WhenProviderFails_PropagatesFailure()
    {
        var provider = new Mock<IReportDataProvider>();
        provider.SetupGet(item => item.ReportType).Returns("Sales");
        provider
            .Setup(item => item.GetDataAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider failed"));
        var generator = new ReportCsvGenerator([provider.Object], new CsvSerializer());

        var exception = Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateAsync(CreateJob("Sales")));

        Assert.That(exception!.Message, Is.EqualTo("provider failed"));
    }

    [Test]
    public void GenerateAsync_WhenSerializerFails_PropagatesFailure()
    {
        var provider = new Mock<IReportDataProvider>();
        provider.SetupGet(item => item.ReportType).Returns("Sales");
        provider
            .Setup(item => item.GetDataAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportDataSet(["Header"], [Array.Empty<string?>()]));
        var generator = new ReportCsvGenerator([provider.Object], new CsvSerializer());

        var exception = Assert.ThrowsAsync<InvalidDataException>(() =>
            generator.GenerateAsync(CreateJob("Sales")));

        Assert.That(exception!.Message, Does.Contain("header contains 1 fields"));
    }

    [Test]
    public void GenerateAsync_WhenCancelled_Throws()
    {
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(() =>
            CreateGenerator().GenerateAsync(CreateJob("Sales"), cancellationSource.Token));
    }

    private static ReportCsvGenerator CreateGenerator() =>
        new([new SalesReportDataProvider()], new CsvSerializer());

    private static ReportJob CreateJob(string reportType) => new()
    {
        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        ReportType = reportType,
        Status = ReportJobStatus.Pending,
        CreatedAt = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)
    };
}


internal sealed class CultureScope : IDisposable
{
    private readonly System.Globalization.CultureInfo originalCulture;
    private readonly System.Globalization.CultureInfo originalUICulture;

    public CultureScope(string cultureName)
    {
        originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        originalUICulture = System.Globalization.CultureInfo.CurrentUICulture;
        var culture = new System.Globalization.CultureInfo(cultureName);
        System.Globalization.CultureInfo.CurrentCulture = culture;
        System.Globalization.CultureInfo.CurrentUICulture = culture;
    }

    public void Dispose()
    {
        System.Globalization.CultureInfo.CurrentCulture = originalCulture;
        System.Globalization.CultureInfo.CurrentUICulture = originalUICulture;
    }
}
