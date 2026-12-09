# Azure Serverless Report Generator

A small portfolio project for learning local, event-driven Azure Functions development with .NET 10. The current implementation accepts report requests, processes them through Azure Queue Storage, generates deterministic CSV output, and stores the generated reports in Azure Blob Storage.

## Project overview

The initial milestones verify that a .NET 10 isolated-worker Azure Functions app can run locally with Docker and Azurite, without an Azure subscription, cloud credentials, or paid services.

### Technology stack

- .NET 10 and C#
- Azure Functions runtime v4
- .NET isolated worker model
- HTTP trigger
- Docker Desktop and Docker Compose
- Azurite for local Blob, Queue, and Table Storage emulation
- NUnit and Moq for unit tests and Azurite integration tests
- Visual Studio Code with the Azure Functions and C# tooling

## Architecture

```text
HTTP GET /api/health
        |
        v
Azure Functions v4 (.NET 10 isolated worker)
        |
        +-- local.settings.json -> UseDevelopmentStorage=true
        |
        +-- Azurite container
             +-- Blob  : 10000
             +-- Queue : 10001
             +-- Table : 10002
```

The current pipeline accepts report submissions, enqueues report jobs, generates deterministic CSV reports, and stores them in Blob Storage. Frontend components, Azure resources, and deployment configuration remain intentionally out of scope.

## Prerequisites

Install or have available on Windows 11:

- .NET 10 SDK
- Azure Functions Core Tools v4
- Docker Desktop
- Visual Studio Code
- Git (optional for source control)

The repository setup was checked with .NET SDK `10.0.303`, Docker `29.5.3`, Docker Compose `v5.1.4`, and VS Code `1.149.0`. Azure Functions Core Tools was not available on the machine at setup time; install the stable v4 tooling before starting the Functions host.

The recommended VS Code extensions are listed in `.vscode/extensions.json`:

- Azure Functions (`ms-azuretools.vscode-azurefunctions`)
- C# Dev Kit (`ms-dotnettools.csdevkit`)
- Container Tools (`ms-azuretools.vscode-containers`)
- Azurite (`Azurite.azurite`)

## Installation and setup

Open PowerShell in the repository root:

```powershell
# Confirm the .NET SDK
 dotnet --version

# Confirm Azure Functions Core Tools v4
 func --version

# Confirm Docker and Compose
 docker --version
 docker compose version
```

If `func` is not recognized, install the stable Azure Functions Core Tools v4 using the official Windows 64-bit installer or the npm method documented by Microsoft. Do not install the v5 preview. After installation, open a new PowerShell window and run `func --version` again.

No Azure sign-in is needed for this project.

## Start Azurite

From the repository root:

```powershell
# Start the local storage emulator in the background
docker compose -f infrastructure/docker-compose.yml up -d

# Check the container status
docker compose -f infrastructure/docker-compose.yml ps

# Follow Azurite logs when troubleshooting
docker compose -f infrastructure/docker-compose.yml logs -f azurite
```

The compose file uses the official `mcr.microsoft.com/azure-storage/azurite` image, binds all three standard service ports, listens on `0.0.0.0` inside the container, and keeps data in the named `azurite-data` Docker volume.

To stop Azurite without deleting local data:

```powershell
docker compose -f infrastructure/docker-compose.yml down
```

## Run Azure Functions locally

With Azurite running, start the Functions host in a second PowerShell window:

```powershell
Set-Location .\src\ReportFunctions
func start --verbose
```

The local settings use:

- `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`
- `ReportStorage__ConnectionString=UseDevelopmentStorage=true` for Blob Storage
- `ReportStorage__ContainerName=reports` for generated CSV files
- `AzureWebJobsStorage=UseDevelopmentStorage=true`

### Queue message contract

Phase 1 sends report jobs to the `report-jobs` Azure Queue Storage queue. The queue client explicitly uses **Base64 message encoding**. The Azure Functions queue configuration in `host.json` also specifies `messageEncoding: "base64"` so the current Queue Trigger uses the same contract.

The application serializes the job payload as JSON and lets the Azure Storage SDK perform the Base64 encoding. Consumers must not Base64-encode the JSON a second time.

`local.settings.json` is ignored by Git. The safe, non-secret equivalent is checked in as `src/ReportFunctions/local.settings.json.example`.

## Health endpoint

With the Functions host running, call:

```powershell
Invoke-RestMethod -Method Get -Uri http://localhost:7071/api/health
```

Expected response:

```json
{
  "status": "Healthy",
  "application": "AzureServerlessReportGenerator",
  "runtime": ".NET 10"
}
```

The endpoint should return HTTP 200.

## Build and test

From the repository root:

```powershell
# Restore NuGet packages
dotnet restore .\AzureServerlessReportGenerator.sln

# Build all projects
dotnet build .\AzureServerlessReportGenerator.sln --configuration Release --no-restore

# Run all tests (unit and Azurite integration tests)
dotnet test .\AzureServerlessReportGenerator.sln --configuration Release --no-build
```

## Test categories

Unit tests do not require Azurite:

```powershell
dotnet test .\AzureServerlessReportGenerator.sln --configuration Release --no-restore --filter "Category!=Integration"
```

Integration tests require the local Azurite Blob and Queue services and the Azure Functions Core Tools v4:

```powershell
docker compose -f infrastructure/docker-compose.yml up -d

dotnet test .\AzureServerlessReportGenerator.sln --configuration Release --no-restore --filter "Category=Integration"
```

The integration tests fail fast with a visible skip when Azurite is unavailable. They verify Queue Storage Base64 handling, successful queue consumption, retries, poison-queue routing, direct Blob uploads, byte-preserving CSV storage, content type, deterministic Blob naming, overwrite behavior, and the actual Functions Host flow from a valid Sales queue message to a stored Blob. The Queue Trigger host test starts a temporary local Functions host with valid Blob configuration and uses bounded timeouts.

Stop Azurite when finished:

```powershell
docker compose -f infrastructure/docker-compose.yml down
```
## Visual Studio Code workflow

1. Open the repository folder in VS Code.
2. Install any recommended extensions shown by VS Code.
3. Run the `Start Azurite` task from **Terminal > Run Task**.
4. Start the Functions host with the `Start Azure Functions` task, or run `func start --verbose` in the Functions project folder.
5. Use the Azure Functions extension to inspect the local function.
6. Use **Run and Debug** with `Attach to .NET Isolated Function` to attach the debugger to the worker process.

## Troubleshooting

```powershell
# See running containers
docker ps

# Inspect Azurite logs
docker compose -f infrastructure/docker-compose.yml logs --tail=100 azurite

# Check whether the storage ports are in use
Get-NetTCPConnection -LocalPort 10000,10001,10002 -ErrorAction SilentlyContinue

# Check Functions Core Tools
func --version

# Clean and rebuild generated .NET output
dotnet clean .\AzureServerlessReportGenerator.sln
dotnet restore .\AzureServerlessReportGenerator.sln
dotnet build .\AzureServerlessReportGenerator.sln
```

If the Functions host reports storage-connection errors, confirm that the Azurite container is running and that ports `10000`, `10001`, and `10002` are available. The health endpoint itself does not use a Blob, Queue, or Table binding, but the local Functions host still expects `AzureWebJobsStorage` to be configured.

## Local-only and cost statement

This project currently runs locally only. It has **not** been deployed to Azure. It does not create Azure resources, require an Azure subscription, require cloud credentials, use a real storage account, or use paid services. Do not run `azd up`, Azure deployment commands, or infrastructure provisioning commands for this project.

## Phase 2.2: CSV generation

The Queue Trigger generates CSV content for the supported `Sales` report type after deserializing, normalizing, and validating a `ReportJob`. The generated output remains a storage-neutral `GeneratedReport` containing a deterministic file name, `text/csv; charset=utf-8` content type, and UTF-8 bytes. Phase 2.3 uploads that content to the configured Blob Storage container.

The sample Sales dataset contains `OrderId`, `OrderDate`, `Customer`, `Product`, `Quantity`, `UnitPrice`, and `Total` columns. CSV output uses CRLF record endings, UTF-8 without a BOM, invariant date and number formatting, empty fields for null values, and RFC-style quoting for commas, quotes, and embedded line breaks.

Blob names use the deterministic form `reports/{ReportJob.Id:N}.csv`. Reprocessing the same job overwrites the same Blob rather than creating a duplicate file, which makes the upload safe under queue retries. Unsupported report types and storage failures remain subject to the existing Queue Trigger retry and poison-queue behavior.

## Phase 2.3: Blob Storage integration

Generated CSV reports are stored in the configured Blob Storage container through `IReportStorage` and `AzureBlobReportStorage`. The Queue Trigger does not depend directly on Azure Blob SDK types. Blob Storage configuration is validated at startup, and connection strings remain in ignored `local.settings.json` files or environment variables rather than tracked source files.

The local Azurite Blob service listens on `127.0.0.1:10000`. Generated files are stored in the configured container, using the deterministic Blob name `reports/{ReportJob.Id:N}.csv`. The current implementation uses in-memory `byte[]` content and explicit overwrite semantics; large-file streaming, report status persistence, and download endpoints are not implemented.
