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

Integration tests require the local Azurite Blob, Queue, and Table services and the Azure Functions Core Tools v4:

```powershell
docker compose -f infrastructure/docker-compose.yml up -d

dotnet test .\AzureServerlessReportGenerator.sln --configuration Release --no-restore --filter "Category=Integration"
```

The integration tests fail fast with a visible skip when Azurite is unavailable. They verify Queue Storage Base64 handling, Table-backed status persistence and leases, successful queue consumption, retries, poison-queue routing, direct Blob uploads, byte-preserving CSV storage, content type, deterministic Blob naming, overwrite behavior, and the actual Functions Host flow from a valid Sales queue message to a stored Blob and Completed status. The Queue Trigger host test starts a temporary local Functions host with valid Blob configuration and uses bounded timeouts.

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

If the Functions host reports storage-connection errors, confirm that the Azurite container is running and that ports `10000`, `10001`, and `10002` are available. The health endpoint itself does not use a Blob, Queue, or Table binding, but the local Functions host still expects `AzureWebJobsStorage`, Blob configuration, and status-table configuration to be available.

## Local-only and cost statement

This project currently runs locally only. It has **not** been deployed to Azure. It does not create Azure resources, require an Azure subscription, require cloud credentials, use a real storage account, or use paid services. Do not run `azd up`, Azure deployment commands, or infrastructure provisioning commands for this project.

## Phase 2.2: CSV generation

The Queue Trigger generates CSV content for the supported `Sales` report type after deserializing, normalizing, and validating a `ReportJob`. The generated output remains a storage-neutral `GeneratedReport` containing a deterministic file name, `text/csv; charset=utf-8` content type, and UTF-8 bytes. Phase 2.3 uploads that content to the configured Blob Storage container.

The sample Sales dataset contains `OrderId`, `OrderDate`, `Customer`, `Product`, `Quantity`, `UnitPrice`, and `Total` columns. CSV output uses CRLF record endings, UTF-8 without a BOM, invariant date and number formatting, empty fields for null values, and RFC-style quoting for commas, quotes, and embedded line breaks.

Blob names use the deterministic form `reports/{ReportJob.Id:N}.csv`. Reprocessing the same job overwrites the same Blob rather than creating a duplicate file, which makes the upload safe under queue retries. Unsupported report types and storage failures remain subject to the existing Queue Trigger retry and poison-queue behavior.

## Phase 2.3: Blob Storage integration

Generated CSV reports are stored in the configured Blob Storage container through `IReportStorage` and `AzureBlobReportStorage`. The Queue Trigger does not depend directly on Azure Blob SDK types. Blob Storage configuration is validated at startup, and connection strings remain in ignored `local.settings.json` files or environment variables rather than tracked source files.

The local Azurite Blob service listens on `127.0.0.1:10000`. Generated files are stored in the configured container, using the deterministic Blob name `reports/{ReportJob.Id:N}.csv`. At Phase 2.3, report generation used in-memory `byte[]` content and download endpoints were not yet implemented. Phase 2.5 subsequently introduced streamed report downloads. Report status persistence is covered by Phase 2.4.

## Phase 2.4: Report status tracking

Report submissions now persist status records in Azure Table Storage and can be queried with `GET /api/reports/{id}`. The local configuration uses `ReportStatusStorage__ConnectionString=UseDevelopmentStorage=true` and `ReportStatusStorage__TableName=reportstatuses`; the Azurite Table service listens on port `10002`.

Statuses are `Pending`, `Processing`, `Completed`, `Failed`, and `SubmissionFailed`. Queue processing claims a 45-second Table-backed lease using ETags, which exceeds the existing 30-second queue visibility timeout. A duplicate delivery that becomes visible while the lease is active is retried; an expired lease may be reclaimed. The fixed lease is not renewed, so processing is still expected to complete within 45 seconds to avoid duplicate work. A report becomes `Completed` only after the deterministic Blob upload succeeds. Ordinary processing failures are rethrown for the existing five-dequeue Queue retry policy. A known report is marked `Failed` by the `report-jobs-poison` trigger after it reaches the poison queue. Table Storage failures from the poison trigger propagate so the host can retry the invocation; because the source queue already ends in `-poison`, no additional automatic poison queue is guaranteed. A valid poison message with no matching status record is logged and acknowledged without creating a record. Malformed messages or messages without a usable report ID are safely logged and acknowledged.

Queue submission classification is operation-based: failures while `CreateIfNotExistsAsync` runs are confirmed rejections because `SendMessageAsync` has not started, while every failure from `SendMessageAsync` is treated as ambiguous because an HTTP status alone cannot prove that the message was not accepted. Timeouts, network failures, and exceptions without an HTTP status are therefore ambiguous during message send. Caller cancellation is propagated. `POST /api/reports` writes `Pending` before queue submission. A confirmed queue rejection is recorded as `SubmissionFailed`; an ambiguous queue outcome remains `Pending` because the message may have been accepted. Table and Queue operations are not transactional, and idempotency, automatic reconciliation, authentication, SAS URLs, and report downloads are not part of this phase.
## Phase 2.5: Report Download API

Completed reports can be downloaded with:

```text
GET /api/reports/{id}/download
```

The endpoint first reads the report status from Table Storage and only retrieves the Blob when the status is `Completed`. The CSV is streamed from Blob Storage as an attachment using the deterministic filename `report-{id:N}.csv` and content type `text/csv; charset=utf-8`.

Response behavior:

- `200` when the completed report Blob exists.
- `400` when the report ID is invalid or empty.
- `404` when the report does not exist or a completed report's Blob is missing.
- `409` when the report is `Pending` or `Processing`, returning `{ "error": "Report is not ready." }`.
- `409` when the report is `Failed` or `SubmissionFailed`, returning `{ "error": "Report is not available." }`.
- `503` when Table Storage or Blob Storage is temporarily unavailable.

Example request:

```powershell
Invoke-WebRequest -Method Get -Uri "http://localhost:7071/api/reports/{id}/download" -OutFile .\report.csv
```

Before Phase 2.6 this endpoint was anonymous. Phase 2.6 now requires a valid JWT and verifies report ownership before any Blob access. The endpoint does not generate SAS URLs or expose Blob URIs.
## Phase 2.6: Authentication and report ownership

Protected report endpoints use local JWT Bearer authentication with HS256. The Functions worker validates the token in custom isolated-worker middleware, stores the validated identity in the invocation `FunctionContext.Items`, and requires the exact `sub` claim as the report owner.

Required local settings are:

```text
Authentication__Issuer=AzureServerlessReportGenerator.Local
Authentication__Audience=AzureServerlessReportGenerator.Api
Authentication__SigningKey=<local-key-with-at-least-32-bytes>
```

Do not put a real signing key in source control or in `local.settings.json.example`. Generate a development-only key locally, for example:

```powershell
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

The following endpoints require a valid JWT:

```text
POST /api/reports
GET  /api/reports/{id}
GET  /api/reports/{id}/download
```

`GET /api/health` remains anonymous and is the only HTTP Function excluded from authentication. Queue and poison-queue triggers are internal worker invocations and do not require JWT authentication.

Every new report stores the exact validated JWT `sub` claim as `OwnerId` in Table Storage. Status and download requests return `404` when the report is missing, owned by another user, or is a legacy record without `OwnerId`. Ownership is checked before Blob Storage access. Existing legacy records are not automatically migrated or assigned to a user.

The local HS256 configuration is intentionally limited to this local project scope. It is not a complete production identity-provider or key-rotation design.
