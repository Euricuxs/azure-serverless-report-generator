using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;

namespace ReportFunctions.Tests;

internal static class AzuriteTestSupport
{
    public const string ConnectionString = "UseDevelopmentStorage=true";
    public const string DefaultContainerName = "reports";
    private const int BlobServicePort = 10000;
    private const int QueueServicePort = 10001;
    private const int TableServicePort = 10002;

    public static Task<bool> IsBlobServiceAvailableAsync() => IsPortAvailableAsync(BlobServicePort);

    public static Task<bool> IsQueueServiceAvailableAsync() => IsPortAvailableAsync(QueueServicePort);

    public static Task<bool> IsTableServiceAvailableAsync() => IsPortAvailableAsync(TableServicePort);

    public static TableServiceClient CreateTableServiceClient() => new(ConnectionString);

    public static TableClient CreateTableClient(string tableName) =>
        CreateTableServiceClient().GetTableClient(tableName);

    public static BlobServiceClient CreateBlobServiceClient()
    {
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = 0;
        options.Retry.Delay = TimeSpan.Zero;
        options.Retry.MaxDelay = TimeSpan.Zero;
        return new BlobServiceClient(ConnectionString, options);
    }

    public static BlobContainerClient CreateBlobContainerClient(string containerName) =>
        CreateBlobServiceClient().GetBlobContainerClient(containerName);

    public static async Task<Exception?> TryDeleteBlobContainerAsync(string containerName)
    {
        try
        {
            await CreateBlobContainerClient(containerName).DeleteIfExistsAsync();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    public static QueueClient CreateQueueClient(string queueName, QueueMessageEncoding messageEncoding)
    {
        var options = new QueueClientOptions
        {
            MessageEncoding = messageEncoding
        };
        options.Retry.MaxRetries = 0;
        options.Retry.Delay = TimeSpan.Zero;
        options.Retry.MaxDelay = TimeSpan.Zero;

        return new QueueClient(ConnectionString, queueName, options);
    }

    public static string FindFunctionProjectDirectory()
    {
        foreach (var startingDirectory in new[]
        {
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory
        })
        {
            var directory = new DirectoryInfo(startingDirectory);

            while (directory is not null)
            {
                var projectPath = Path.Combine(directory.FullName, "src", "ReportFunctions", "ReportFunctions.csproj");

                if (File.Exists(projectPath))
                {
                    return Path.Combine(directory.FullName, "src", "ReportFunctions");
                }

                directory = directory.Parent;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate src/ReportFunctions/ReportFunctions.csproj from the test working directory or test output directory.");
    }

    public static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        TimeSpan timeout,
        TimeSpan pollingInterval,
        string description)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        Exception? lastException = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                if (await condition())
                {
                    return;
                }
            }
            catch (Exception exception)
            {
                lastException = exception;
            }

            await Task.Delay(pollingInterval);
        }

        var detail = lastException is null
            ? string.Empty
            : $" Last error: {lastException.Message}";

        throw new TimeoutException($"Timed out waiting for {description}.{detail}");
    }

    public static async Task<bool> QueueContainsMessageAsync(QueueClient queueClient, string expectedMessage)
    {
        var messages = await queueClient.PeekMessagesAsync(maxMessages: 32);
        return messages.Value.Any(message => message.MessageText == expectedMessage);
    }

    public static async Task DeleteMatchingMessagesAsync(QueueClient queueClient, ISet<string> messageTexts)
    {
        while (true)
        {
            var messages = await queueClient.ReceiveMessagesAsync(maxMessages: 32, visibilityTimeout: TimeSpan.FromSeconds(5));
            var matchingMessages = messages.Value
                .Where(message => messageTexts.Contains(message.MessageText))
                .ToArray();

            if (matchingMessages.Length == 0)
            {
                return;
            }

            foreach (var message in matchingMessages)
            {
                await queueClient.DeleteMessageAsync(message.MessageId, message.PopReceipt);
            }
        }
    }

    private static async Task<bool> IsPortAvailableAsync(int port)
    {
        using var client = new TcpClient();
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationSource.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}

internal sealed class FunctionsHostProcess : IAsyncDisposable
{
    private readonly Process process;
    private readonly StringBuilder output = new();
    private readonly object outputLock = new();
    private readonly Task standardOutputTask;
    private readonly Task standardErrorTask;

    public string StatusTableName { get; }

    private FunctionsHostProcess(Process process, string statusTableName)
    {
        this.process = process;
        StatusTableName = statusTableName;
        standardOutputTask = CaptureAsync(process.StandardOutput);
        standardErrorTask = CaptureAsync(process.StandardError);
    }

    public string Output
    {
        get
        {
            lock (outputLock)
            {
                return output.ToString();
            }
        }
    }

    public static async Task<FunctionsHostProcess> StartAsync(
        int port,
        string containerName = AzuriteTestSupport.DefaultContainerName,
        string? statusTableName = null,
        string? storageConnectionString = null)
    {
        storageConnectionString ??= AzuriteTestSupport.ConnectionString;
        var startInfo = new ProcessStartInfo
        {
            FileName = "func",
            WorkingDirectory = AzuriteTestSupport.FindFunctionProjectDirectory(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add("start");
        startInfo.ArgumentList.Add("--verbose");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        startInfo.Environment["AzureWebJobsStorage"] = storageConnectionString;
        startInfo.Environment["FUNCTIONS_WORKER_RUNTIME"] = "dotnet-isolated";
        startInfo.Environment["ReportStorage__ConnectionString"] = storageConnectionString;
        startInfo.Environment["ReportStorage__ContainerName"] = containerName;
        startInfo.Environment["ReportStatusStorage__ConnectionString"] = storageConnectionString;
        statusTableName ??= $"reportstatuses{Guid.NewGuid():N}";
        startInfo.Environment["ReportStatusStorage__TableName"] = statusTableName;
        startInfo.Environment["Authentication__Issuer"] = AuthenticationTestSupport.Issuer;
        startInfo.Environment["Authentication__Audience"] = AuthenticationTestSupport.Audience;
        startInfo.Environment["Authentication__SigningKey"] = AuthenticationTestSupport.SigningKey;

        Process process;

        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Azure Functions Core Tools returned no process instance.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "Could not start Azure Functions Core Tools. Ensure func is installed and available on PATH.",
                exception);
        }

        var host = new FunctionsHostProcess(process, statusTableName);

        try
        {
            await host.WaitForReadyAsync(port);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        await Task.WhenAll(standardOutputTask, standardErrorTask);
        process.Dispose();
    }

    private async Task WaitForReadyAsync(int port)
    {
        using var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        try
        {
            await AzuriteTestSupport.WaitUntilAsync(
                async () =>
                {
                    if (process.HasExited)
                    {
                        throw new InvalidOperationException(
                            $"Azure Functions host exited before becoming ready. Output:{Environment.NewLine}{Output}");
                    }

                    using var response = await httpClient.GetAsync($"http://127.0.0.1:{port}/api/health");
                    return response.IsSuccessStatusCode;
                },
                TimeSpan.FromSeconds(90),
                TimeSpan.FromMilliseconds(500),
                "the Azure Functions host health endpoint");

            await AzuriteTestSupport.WaitUntilAsync(
                () => Task.FromResult(Output.Contains("ProcessReportJob", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(250),
                "the ProcessReportJob function to be discovered");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Azure Functions host did not become ready. Output:{Environment.NewLine}{Output}",
                exception);
        }
    }

    private async Task CaptureAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            lock (outputLock)
            {
                output.AppendLine(line);
            }
        }
    }
}
