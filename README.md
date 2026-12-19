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

Integration tests use the local Azurite Blob, Queue, and Table services; when a required service is unavailable, the affected tests report a visible skip. Coverage includes Queue Storage Base64 handling, Table-backed status persistence and ETag-protected leases, successful queue consumption, retry and poison-queue routing, direct Blob uploads, byte-preserving CSV storage, content type, deterministic Blob naming and overwrite behavior, reliability transition scenarios, and Functions Host flows for queue processing and authenticated downloads. The Queue Trigger host tests start temporary local Functions hosts with local storage configuration and bounded timeouts.

Stop Azurite when finished:

```powershell
docker compose -f infrastructure/docker-compose.yml down
```
## Phase 2.10: Final local verification runbook

This runbook verifies the complete local report lifecycle without Azure credentials or cloud resources.

### Start local infrastructure

From the repository root:

```powershell
docker compose -f .\infrastructure\docker-compose.yml up -d
docker compose -f .\infrastructure\docker-compose.yml ps
```

In a second PowerShell window, start the Functions Host:

```powershell
Set-Location .\src\ReportFunctions
func start --verbose
```

Verify the anonymous health endpoint:

```powershell
Invoke-RestMethod -Method Get -Uri http://localhost:7071/api/health
```

### Create a local development JWT

Use a development-only signing key. The key is supplied through the local environment in this example and is never printed by the application:

```powershell
$env:Authentication__Issuer = "AzureServerlessReportGenerator.Local"
$env:Authentication__Audience = "AzureServerlessReportGenerator.Api"
$env:Authentication__SigningKey = [Convert]::ToBase64String(
    [Security.Cryptography.RandomNumberGenerator]::GetBytes(32))

function ConvertTo-Base64Url([byte[]] $Bytes) {
    ([Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'))
}

function New-LocalJwt([string] $Subject) {
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $header = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"HS256","typ":"JWT"}'))
    $payloadObject = @{
        iss = $env:Authentication__Issuer
        aud = $env:Authentication__Audience
        sub = $Subject
        nbf = $now - 60
        exp = $now + 600
    }
    $payload = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes(($payloadObject | ConvertTo-Json -Compress)))
    $signingInput = "$header.$payload"
    $hmac = [Security.Cryptography.HMACSHA256]::new(
        [Text.Encoding]::UTF8.GetBytes($env:Authentication__SigningKey))
    $signature = ConvertTo-Base64Url ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes($signingInput)))
    "$signingInput.$signature"
}

$ownerToken = New-LocalJwt "user-a"
$otherToken = New-LocalJwt "user-b"
```

### Submit, poll, and download a report

```powershell
$headers = @{ Authorization = "Bearer $ownerToken" }
$submission = Invoke-RestMethod `
    -Method Post `
    -Uri http://localhost:7071/api/reports `
    -Headers $headers `
    -ContentType 'application/json' `
    -Body '{"reportType":"Sales"}'

$reportId = $submission.id
$submission

$status = $null
for ($attempt = 0; $attempt -lt 60; $attempt++) {
    $status = Invoke-RestMethod `
        -Method Get `
        -Uri "http://localhost:7071/api/reports/$reportId" `
        -Headers $headers
    if ($status.status -eq 'Completed' -or
        $status.status -eq 'Failed' -or
        $status.status -eq 'SubmissionFailed') {
        break
    }
    Start-Sleep -Seconds 1
}
$status

Invoke-WebRequest `
    -Method Get `
    -Uri "http://localhost:7071/api/reports/$reportId/download" `
    -Headers $headers `
    -OutFile ".\report-$reportId.csv"
```

Verify ownership enforcement with the second local identity:

```powershell
$otherHeaders = @{ Authorization = "Bearer $otherToken" }
Invoke-WebRequest `
    -Method Get `
    -Uri "http://localhost:7071/api/reports/$reportId" `
    -Headers $otherHeaders `
    -SkipHttpErrorCheck

Invoke-WebRequest `
    -Method Get `
    -Uri "http://localhost:7071/api/reports/$reportId/download" `
    -Headers $otherHeaders `
    -SkipHttpErrorCheck
```

Both cross-owner requests should return `404`.

### Run reconciliation

With Azurite still running:

```powershell
dotnet run --project .\src\ReportReconciliationTool -- --json
$jsonExitCode = $LASTEXITCODE
$jsonExitCode

dotnet run --project .\src\ReportReconciliationTool --
$humanExitCode = $LASTEXITCODE
$humanExitCode
```

Exit codes are:

- `0`: complete scan, including a complete scan with findings
- `1`: configuration or operational failure
- `2`: incomplete scan or cancellation

Reconciliation is detection-only. It does not change Table records, Queue messages, or Blobs.

### Cleanup and shutdown

Stop the Functions Host with `Ctrl+C`, then stop Azurite:

```powershell
docker compose -f .\infrastructure\docker-compose.yml down
```

The generated CSV file can be removed manually after verification. Do not commit local settings, signing keys, generated reports, or test output.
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

Blob names use the deterministic form `reports/{ReportJob.Id:N}.csv`. Reprocessing the same job overwrites the same Blob rather than creating a duplicate file, which makes repeated uploads target the same object. Unsupported report types and storage failures remain subject to the Queue Trigger retry and poison-queue behavior documented under Phase 2.7.

## Phase 2.3: Blob Storage integration

Generated CSV reports are stored in the configured Blob Storage container through `IReportStorage` and `AzureBlobReportStorage`. The Queue Trigger does not depend directly on Azure Blob SDK types. Blob Storage configuration is validated at startup, and connection strings remain in ignored `local.settings.json` files or environment variables rather than tracked source files.

The local Azurite Blob service listens on `127.0.0.1:10000`. Generated files are stored in the configured container, using the deterministic Blob name `reports/{ReportJob.Id:N}.csv`. At Phase 2.3, report generation used in-memory `byte[]` content and download endpoints were not yet implemented. Phase 2.5 subsequently introduced streamed report downloads. Report status persistence is covered by Phase 2.4.

## Phase 2.4: Report status tracking

Report submissions now persist status records in Azure Table Storage and can be queried with `GET /api/reports/{id}`. The local configuration uses `ReportStatusStorage__ConnectionString=UseDevelopmentStorage=true` and `ReportStatusStorage__TableName=reportstatuses`; the Azurite Table service listens on port `10002`.

Statuses are `Pending`, `Processing`, `Completed`, `Failed`, and `SubmissionFailed`. Queue processing claims a 45-second Table Storage lease using ETags. This lease is application-level processing state; it is not the Queue Storage message invisibility duration. The fixed lease is not renewed, and the current Sales report workload is expected to complete within the lease. An unexpired lease prevents another worker from claiming the report; after expiration, a later queue delivery may reclaim it. Completion requires the current lease ID and an unexpired lease, so a stale worker cannot complete a newer attempt.

The Queue Trigger configuration in `src/ReportFunctions/host.json` sets `queues.visibilityTimeout` to `00:01:00` and `maxDequeueCount` to `5`. `visibilityTimeout` is the delay before the host retries a failed invocation; it is not the normal message invisibility duration while a function is running. Queue Storage controls message visibility during execution. If the Functions host crashes, the message becomes eligible again according to Queue Storage visibility behavior because the host cannot apply its failure retry delay. After the configured dequeue limit is reached, the Azure Functions runtime moves the message to `report-jobs-poison`, where the poison trigger handles its report status.

Poison status transitions use ETag-protected Table updates. If an update conflicts, the repository rereads the current entity before deciding whether to retry, with a maximum of three attempts. `Completed`, `Failed`, and `SubmissionFailed` remain unchanged; an active `Processing` lease is preserved; an expired `Processing` record or a `Pending` record may be marked `Failed`. A missing status record is logged and acknowledged without creating an entity. If a poison message finds a newer active processing lease, it is acknowledged without changing the report; the active main-queue attempt remains responsible for its own retry or completion. A persistent ETag conflict is propagated as a retryable poison-trigger failure. Other Table Storage failures also propagate so the host can retry the invocation. Malformed messages or messages without a usable report ID are logged and acknowledged.

A report becomes `Completed` only after the deterministic Blob upload and Table status update succeed. If Blob upload succeeds but Table completion persistence fails, the function invocation fails and the queue retry repeats generation and uploads to the same deterministic Blob name, overwriting that Blob. If retries are exhausted, poison handling marks the report `Failed` when its current state is eligible. The Blob may remain as an orphan; Blob existence alone does not change a `Failed` report to `Completed`, and the download API refuses reports whose status is not `Completed`.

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

## Phase 2.7: Reliability and failure recovery

Queue retry timing, the independent Table processing lease, poison transitions, ETag conflict handling, and Blob/Table partial-failure behavior are described above. Phase 2.7 retains the existing queue contract, deterministic Blob naming, and local Azurite-based workflow.

## Phase 2.8: Observability and structured logging

The application uses the standard .NET `ILogger<T>` infrastructure with a centralized event catalog in `src/ReportFunctions/Logging/ReportLog.cs`. Important lifecycle events use stable EventIds in the `2800`-`2820` range and structured named properties.

`ReportJobId` is the primary correlation value and is included explicitly on important report lifecycle events. Logging scopes are supplemental only; report correlation does not depend on scopes appearing in Functions Host console output. Processing logs use the persisted Table `AttemptCount` and measure `ProcessingDurationMs` from successful processing claim through completion or failure.

Application-generated failure logs use allowlisted metadata such as exception type, Azure status code, sanitized error code, failure category, storage operation, and queue stage. They do not log exception messages, `Exception.ToString()`, inner exception messages, raw responses, request URIs or headers, connection strings, tokens, SAS values, report contents, queue messages, or stack traces as structured properties. Queue-trigger exceptions are still rethrown unchanged so the Functions Host can apply its existing retry and poison-queue behavior. Functions Host diagnostics remain outside complete application control.

Expected client-side HTTP rejections are not logged at Warning or Error by default. Missing completed Blobs are Warning-level consistency failures; storage dependency failures are Error-level. Authentication diagnostics remain Debug-level and do not include tokens, claims, headers, or owner identities. Phase 2.8 does not add cloud monitoring, deployment, new packages, new correlation IDs, or queue-contract changes.

## Phase 2.9: Reconciliation and recovery

Phase 2.9 adds a local-only, manually invoked, detection-only reconciliation tool. It scans the configured report status Table partition and report Blob container, compares the independently observed state, and prints a sanitized report. It does not repair inconsistencies.

Start Azurite before running the tool:

```powershell
docker compose -f infrastructure/docker-compose.yml up -d
dotnet run --project .\src\ReportReconciliationTool --
```

The tool reads environment variables using the existing configuration names. It also reads the ignored `src/ReportFunctions/local.settings.json` `Values` object when present, without modifying or printing its values. Environment variables take precedence. The dedicated settings are:

```text
ReportStorage__ConnectionString=UseDevelopmentStorage=true
ReportStorage__ContainerName=reports
ReportStatusStorage__ConnectionString=UseDevelopmentStorage=true
ReportStatusStorage__TableName=reportstatuses
Reconciliation__PendingAgeThresholdMinutes=15
```

For local convenience, the tool falls back to `AzureWebJobsStorage`, the `reports` container, and the `reportstatuses` Table when dedicated values are not present. A pending-age override can also be supplied on the command line:

```powershell
dotnet run --project .\src\ReportReconciliationTool -- --pending-age-minutes 30
# Optional machine-readable output:
dotnet run --project .\src\ReportReconciliationTool -- --json
```

A complete scan exits with code `0`, even when findings are present. An incomplete scan exits with code `2`; an operational or configuration failure exits with code `1`. Cancellation also returns code `2`.

The supported findings are:

- `PendingMayBeStuck`: a `Pending` record is older than the configured 15-minute default threshold. This does not prove that a Queue message is absent because Queue and Table operations are not transactional and a message may be invisible or delayed.
- `ExpiredProcessingLease`: a persisted `Processing` lease has expired. Existing Queue retry and lease-reclamation behavior remains responsible for recovery; the tool does not clear or replace the lease.
- `CompletedBlobMissing`: a completed Blob scan established that the deterministic Blob for a `Completed` report is absent.
- `CompletedBlobReferenceInvalid`: a `Completed` record does not reference the configured container and `reports/{id:N}.csv` name.
- `CompletedBlobContentTypeMismatch` and `CompletedBlobLengthMismatch`: completed Table metadata differs from the observed Blob properties.
- `NonCompletedReportHasBlob`: a deterministic Blob exists for a report that is not `Completed`. An active Processing lease may make this normal during completion; Blob presence alone never promotes the report to `Completed`.
- `OrphanBlobCandidate`: a deterministic Blob has no matching Table record after both scans completed. It is a candidate only; the tool never deletes it.
- `UnknownBlobName`: a Blob in the configured report container does not follow the deterministic report naming contract.
- `StatusRecordUnreadable`: a Table entity could not be converted using the existing status conventions.
- `InspectionIncomplete`: Table or Blob enumeration did not complete.

Table and Blob scans are not atomic. Missing-Blob conclusions are suppressed when Blob enumeration is incomplete. Orphan conclusions are suppressed when either the Table or Blob scan is incomplete. Storage failures are reported as incomplete inspection rather than being treated as missing records or missing Blobs. Malformed Table entities are surfaced and make the Table scan incomplete.

The reconciliation operation is read-only: it does not update Table status, enqueue Queue messages, regenerate reports, delete or overwrite Blobs, or add a persistence table. It does not replace the existing 45-second processing lease, 60-second Queue retry timing, maximum dequeue count, poison-queue handling, deterministic Blob overwrite behavior, JWT validation, or owner authorization. No public administration endpoint or Timer trigger was added.

Structured reconciliation EventIds use the `2830`-`2834` range. Logs and console output omit owner identities, tokens, connection strings, SAS values, Blob URI query strings, Queue message bodies, report contents, raw exception messages, and stack traces. Findings can be repeated by later scans; Phase 2.9 intentionally does not persist reconciliation history.
