using System.Diagnostics;
using System.Linq;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Azure.Storage.Queues;
using Azure.Core;

namespace ReportFunctions.Tests;

internal static class AzuriteTestSupport
{
    public const string ConnectionString = "UseDevelopmentStorage=true";
    private const int QueueServicePort = 10001;

    public static async Task<bool> IsQueueServiceAvailableAsync()
    {
        using var client = new TcpClient();
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        try
        {
            await client.ConnectAsync(IPAddress.Loopback, QueueServicePort, cancellationSource.Token);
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
}

internal sealed class FunctionsHostProcess : IAsyncDisposable
{
    private readonly Process process;
    private readonly StringBuilder output = new();
    private readonly object outputLock = new();
    private readonly Task standardOutputTask;
    private readonly Task standardErrorTask;

    private FunctionsHostProcess(Process process)
    {
        this.process = process;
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

    public static async Task<FunctionsHostProcess> StartAsync(int port)
    {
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
        startInfo.Environment["AzureWebJobsStorage"] = AzuriteTestSupport.ConnectionString;
        startInfo.Environment["FUNCTIONS_WORKER_RUNTIME"] = "dotnet-isolated";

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

        var host = new FunctionsHostProcess(process);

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



