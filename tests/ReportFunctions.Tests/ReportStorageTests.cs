using System.Text;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class BlobUriSanitizerTests
{
    [Test]
    public void RemoveQueryAndFragment_PreservesUriComponentsWithoutSas()
    {
        var original = new Uri("https://storage.example.test:8443/container/reports/file.csv");

        var result = BlobUriSanitizer.RemoveQueryAndFragment(original);

        Assert.Multiple(() =>
        {
            Assert.That(result.Query, Is.Empty);
            Assert.That(result.Fragment, Is.Empty);
            Assert.That(result.Scheme, Is.EqualTo(original.Scheme));
            Assert.That(result.Host, Is.EqualTo(original.Host));
            Assert.That(result.Port, Is.EqualTo(original.Port));
            Assert.That(result.AbsolutePath, Is.EqualTo(original.AbsolutePath));
        });
    }

    [Test]
    public void RemoveQueryAndFragment_RemovesSasParametersAndPreservesUriComponents()
    {
        var original = new Uri("https://storage.example.test:8443/container/reports/file.csv?sv=2023-11-03&se=2030-01-01T00%3A00%3A00Z&sp=r&sig=secret-signature#fragment");

        var result = BlobUriSanitizer.RemoveQueryAndFragment(original);
        var serializedResult = result.AbsoluteUri;

        Assert.Multiple(() =>
        {
            Assert.That(result.Query, Is.Empty);
            Assert.That(result.Fragment, Is.Empty);
            Assert.That(result.Scheme, Is.EqualTo(original.Scheme));
            Assert.That(result.Host, Is.EqualTo(original.Host));
            Assert.That(result.Port, Is.EqualTo(original.Port));
            Assert.That(result.AbsolutePath, Is.EqualTo(original.AbsolutePath));
            Assert.That(serializedResult, Does.Not.Contain("?"));
            Assert.That(serializedResult, Does.Not.Contain("#"));
            Assert.That(serializedResult, Does.Not.Contain("sv="));
            Assert.That(serializedResult, Does.Not.Contain("se="));
            Assert.That(serializedResult, Does.Not.Contain("sig="));
        });
    }
}

[TestFixture]
public sealed class ReportBlobNameTests
{
    [Test]
    public void For_IsDeterministicAndUsesExpectedPath()
    {
        var job = CreateJob(Guid.Parse("11111111-1111-1111-1111-111111111111"));

        Assert.That(ReportBlobName.For(job), Is.EqualTo("reports/11111111111111111111111111111111.csv"));
        Assert.That(ReportBlobName.For(job), Is.EqualTo(ReportBlobName.For(job)));
    }

    [Test]
    public void For_UsesDifferentNamesForDifferentJobs()
    {
        var first = ReportBlobName.For(CreateJob(Guid.Parse("11111111-1111-1111-1111-111111111111")));
        var second = ReportBlobName.For(CreateJob(Guid.Parse("22222222-2222-2222-2222-222222222222")));

        Assert.That(first, Is.Not.EqualTo(second));
    }

    [Test]
    public void For_DoesNotIncludeUserControlledReportType()
    {
        var job = CreateJob(Guid.Parse("11111111-1111-1111-1111-111111111111"), "../../secret");

        var name = ReportBlobName.For(job);

        Assert.Multiple(() =>
        {
            Assert.That(name, Does.StartWith("reports/"));
            Assert.That(name, Does.EndWith(".csv"));
            Assert.That(name, Does.Not.Contain("secret"));
            Assert.That(name, Does.Not.Contain(".."));
        });
    }

    private static ReportJob CreateJob(Guid id, string reportType = "Sales") => new()
    {
        Id = id,
        ReportType = reportType,
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };
}

[TestFixture]
public sealed class ReportStorageOptionsTests
{
    [TestCase("reports", true)]
    [TestCase("phase23-test-1", true)]
    [TestCase("a", false)]
    [TestCase("ab", false)]
    [TestCase("Reports", false)]
    [TestCase("reports_1", false)]
    [TestCase("reports--test", false)]
    [TestCase("-reports", false)]
    [TestCase("reports-", false)]
    public void IsValidContainerName_ReturnsExpectedResult(string name, bool expected)
    {
        Assert.That(ReportStorageOptions.IsValidContainerName(name), Is.EqualTo(expected));
    }

    [Test]
    public void Validate_RejectsMissingValuesWithoutExposingConnectionString()
    {
        var options = new ReportStorageOptions
        {
            ConnectionString = "secret-connection-string",
            ContainerName = ""
        };

        var errors = ReportStorageOptions.Validate(options);

        Assert.Multiple(() =>
        {
            Assert.That(errors, Does.Contain("ReportStorage container name is required."));
            Assert.That(string.Join(" ", errors), Does.Not.Contain(options.ConnectionString));
        });
    }

    [Test]
    public void Validate_RejectsInvalidContainerName()
    {
        var errors = ReportStorageOptions.Validate(new ReportStorageOptions
        {
            ConnectionString = "UseDevelopmentStorage=true",
            ContainerName = "Invalid_Name"
        });

        Assert.That(errors, Has.Count.EqualTo(1));
    }

    [TestCase("", "reports", "ReportStorage connection string is required.")]
    [TestCase("UseDevelopmentStorage=true", "", "ReportStorage container name is required.")]
    [TestCase("UseDevelopmentStorage=true", "Invalid_Name", "ReportStorage container name must be 3-63 characters")]
    [TestCase("UseDevelopmentStorage=true", "reports--archive", "ReportStorage container name must be 3-63 characters")]
    public void OptionsPipeline_PreservesSpecificValidationErrors(
        string connectionString,
        string containerName,
        string expectedError)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<ReportStorageOptions>, ReportStorageOptionsValidator>();
        services.AddOptions<ReportStorageOptions>()
            .ValidateOnStart()
            .Configure(options =>
            {
                options.ConnectionString = connectionString;
                options.ContainerName = containerName;
            });

        using var provider = services.BuildServiceProvider();
        var exception = Assert.Throws<OptionsValidationException>(() =>
        {
            _ = provider.GetRequiredService<IOptions<ReportStorageOptions>>().Value;
        });

        Assert.Multiple(() =>
        {
            Assert.That(string.Join(" ", exception!.Failures), Does.Contain(expectedError));
            if (!string.IsNullOrEmpty(connectionString))
            {
                Assert.That(string.Join(" ", exception.Failures), Does.Not.Contain(connectionString));
            }
        });
    }

    [Test]
    public void Validate_AcceptsAzuriteConfiguration()
    {
        var errors = ReportStorageOptions.Validate(new ReportStorageOptions
        {
            ConnectionString = "UseDevelopmentStorage=true",
            ContainerName = "reports"
        });

        Assert.That(errors, Is.Empty);
    }
}

[TestFixture]
public sealed class AzureBlobReportStorageUnitTests
{
    [Test]
    public void Constructor_RejectsInvalidOptions()
    {
        var client = new BlobServiceClient(AzuriteTestSupport.ConnectionString);
        var options = Options.Create(new ReportStorageOptions());

        var exception = Assert.Throws<InvalidOperationException>(() => new AzureBlobReportStorage(client, options));

        Assert.That(exception!.Message, Does.Not.Contain("UseDevelopmentStorage"));
    }

    [Test]
    public void StoreAsync_WhenCancelledBeforeUpload_ThrowsCancellation()
    {
        var client = new BlobServiceClient(AzuriteTestSupport.ConnectionString);
        var options = Options.Create(new ReportStorageOptions
        {
            ConnectionString = AzuriteTestSupport.ConnectionString,
            ContainerName = "reports"
        });
        var storage = new AzureBlobReportStorage(client, options);
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(() => storage.StoreAsync(
            CreateJob(),
            CreateReport(),
            cancellationSource.Token));
    }

    [Test]
    public void StorageReference_ContainsStorageNeutralMetadataShape()
    {
        var reference = new ReportStorageReference(
            "reports",
            "reports/job.csv",
            new Uri("http://127.0.0.1:10000/devstoreaccount1/reports/reports/job.csv"),
            "text/csv; charset=utf-8",
            3);

        Assert.Multiple(() =>
        {
            Assert.That(reference.ContainerName, Is.EqualTo("reports"));
            Assert.That(reference.BlobName, Is.EqualTo("reports/job.csv"));
            Assert.That(reference.ContentType, Is.EqualTo("text/csv; charset=utf-8"));
            Assert.That(reference.ContentLength, Is.EqualTo(3));
        });
    }

    private static ReportJob CreateJob() => new()
    {
        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static GeneratedReport CreateReport() => new(
        "report.csv",
        ReportCsvGenerator.CsvContentType,
        Encoding.UTF8.GetBytes("a,b\r\n1,2\r\n"));
}

[TestFixture]
public sealed class AzureBlobReportStorageUriWiringTests
{
    [Test]
    public async Task StoreAsync_ReturnsSanitizedUriWhenBlobClientHasSasUri()
    {
        var capturedUris = new List<Uri>();
        var clientOptions = new BlobClientOptions
        {
            Transport = new HttpClientTransport(new CapturingHandler(capturedUris))
        };
        clientOptions.Retry.MaxRetries = 0;
        var connectionString =
            "BlobEndpoint=https://storage.example.test:8443/;" +
            "SharedAccessSignature=sv=2023-11-03&se=2030-01-01T00%3A00%3A00Z&sp=r&sig=secret-signature";
        var blobServiceClient = new BlobServiceClient(connectionString, clientOptions);
        var storage = new AzureBlobReportStorage(
            blobServiceClient,
            Options.Create(new ReportStorageOptions
            {
                ConnectionString = connectionString,
                ContainerName = "reports"
            }));
        var reportJob = new ReportJob
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var generatedReport = new GeneratedReport(
            "report.csv",
            ReportCsvGenerator.CsvContentType,
            Encoding.UTF8.GetBytes("OrderId,Customer\r\nSO-1,Café\r\n"));

        var reference = await storage.StoreAsync(reportJob, generatedReport);

        Assert.Multiple(() =>
        {
            Assert.That(capturedUris, Is.Not.Empty);
            Assert.That(capturedUris, Has.All.Matches<Uri>(uri => uri.Query.Contains("sig=secret-signature", StringComparison.Ordinal)));
            Assert.That(reference.BlobUri.Query, Is.Empty);
            Assert.That(reference.BlobUri.Fragment, Is.Empty);
            Assert.That(reference.BlobUri.Scheme, Is.EqualTo("https"));
            Assert.That(reference.BlobUri.Host, Is.EqualTo("storage.example.test"));
            Assert.That(reference.BlobUri.Port, Is.EqualTo(8443));
            Assert.That(reference.BlobUri.AbsolutePath, Is.EqualTo("/reports/reports/11111111111111111111111111111111.csv"));
            Assert.That(reference.BlobUri.AbsoluteUri, Does.Not.Contain("sv="));
            Assert.That(reference.BlobUri.AbsoluteUri, Does.Not.Contain("se="));
            Assert.That(reference.BlobUri.AbsoluteUri, Does.Not.Contain("sig="));
            Assert.That(reference.ContentType, Is.EqualTo(generatedReport.ContentType));
            Assert.That(reference.ContentLength, Is.EqualTo(generatedReport.Content.LongLength));
        });
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<Uri> capturedUris;

        public CapturingHandler(List<Uri> capturedUris) => this.capturedUris = capturedUris;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            capturedUris.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            });
        }
    }
}

[TestFixture]
public sealed class AzureBlobReportStorageDownloadUnitTests
{
    [Test]
    public void DownloadAsync_WithMismatchedContainer_RejectsLocationBeforeRequest()
    {
        var handler = new RecordingHandler();
        var storage = CreateStorage(handler);

        var exception = Assert.ThrowsAsync<ArgumentException>(() => storage.DownloadAsync(
            new ReportStorageLocation("other-container", "reports/file.csv")));

        Assert.That(exception!.Message, Does.Not.Contain("secret"));
        Assert.That(handler.Requests, Is.Empty);
    }

    [TestCase("")]
    [TestCase("/reports/file.csv")]
    [TestCase("reports\\file.csv")]
    [TestCase("reports/../file.csv")]
    public void DownloadAsync_WithInvalidBlobName_RejectsLocationBeforeRequest(string blobName)
    {
        var handler = new RecordingHandler();
        var storage = CreateStorage(handler);

        Assert.ThrowsAsync<ArgumentException>(() => storage.DownloadAsync(
            new ReportStorageLocation("reports", blobName)));

        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public void DownloadAsync_WhenCancelledBeforeRequest_PropagatesCancellation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var handler = new RecordingHandler();
        var storage = CreateStorage(handler);

        Assert.ThrowsAsync<OperationCanceledException>(() => storage.DownloadAsync(
            new ReportStorageLocation("reports", "reports/file.csv"),
            source.Token));
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public void DownloadAsync_WhenBlobIsMissing_ThrowsApplicationException()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        var storage = CreateStorage(handler);

        Assert.ThrowsAsync<ReportBlobNotFoundException>(() => storage.DownloadAsync(
            new ReportStorageLocation("reports", "reports/missing.csv")));
    }

    private static AzureBlobReportStorage CreateStorage(RecordingHandler handler)
    {
        var clientOptions = new BlobClientOptions
        {
            Transport = new Azure.Core.Pipeline.HttpClientTransport(handler)
        };
        clientOptions.Retry.MaxRetries = 0;
        var connectionString =
            "BlobEndpoint=https://storage.example.test:8443/;" +
            "SharedAccessSignature=sv=2023-11-03&se=2030-01-01T00%3A00%3A00Z&sp=r&sig=secret-signature";
        return new AzureBlobReportStorage(
            new BlobServiceClient(connectionString, clientOptions),
            Options.Create(new ReportStorageOptions
            {
                ConnectionString = connectionString,
                ContainerName = "reports"
            }));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> responseFactory;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage>? responseFactory = null)
        {
            this.responseFactory = responseFactory ?? (_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            });
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(responseFactory(request));
        }
    }
}
