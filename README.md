# Azure Serverless Report Generator

A backend/serverless .NET application that accepts authenticated report requests, processes them asynchronously with Azure Queue Storage, generates deterministic CSV output, and stores the result in Azure Blob Storage. Azure Table Storage tracks report ownership, status, and processing metadata.

The project is designed for **local development and portfolio demonstration** with Docker and Azurite. It does not require an Azure subscription, Azure credentials, paid services, or cloud deployment.

## What this project demonstrates

- .NET 10 and Azure Functions v4 using the isolated worker model.
- Authenticated HTTP APIs with local HS256 JWT validation.
- Owner-scoped report status and download access.
- Asynchronous Queue Storage processing.
- Deterministic CSV generation and Blob Storage persistence.
- Table Storage status tracking with ETag-aware concurrency.
- A 45-second application processing lease and a 60-second queue retry visibility delay.
- Poison-queue handling after the configured dequeue limit.
- Structured, correlated logging with safe exception metadata.
- A read-only reconciliation CLI for detecting Table/Blob inconsistencies.
- Unit, Azurite integration, and end-to-end Functions Host test coverage.

This is a backend/serverless project; it does not include a frontend application.

## Architecture

```mermaid
flowchart LR
    C[Client] -->|JWT Bearer token| API[Authenticated HTTP API]
    API -->|Create Pending status| T[(Azure Table Storage)]
    API -->|Enqueue ReportJob| Q[(Azure Queue Storage)]
    Q --> W[Azure Functions queue worker]
    W --> G[CSV generation]
    G --> B[(Azure Blob Storage)]
    B -->|Persist storage metadata| T
    API --> S[Status API]
    API --> D[Download API]
    S --> T
    D --> T
    D --> B
    R[Reconciliation CLI] -->|Read-only scan| T
    R -->|Read-only scan| B
```

Processing flow:

1. An authenticated client submits a report request.
2. The HTTP function creates a `Pending` Table record containing the validated owner subject.
3. The request is serialized as a JSON `ReportJob` and sent to the `report-jobs` Queue using Base64 message encoding.
4. The Queue-triggered Functions worker claims the report with an ETag-protected processing lease.
5. The worker generates deterministic CSV bytes and uploads `reports/{id:N}.csv` to Blob Storage.
6. The worker records the completed Blob reference and metadata in Table Storage.
7. The owner can query status or download the completed CSV.
8. The reconciliation CLI independently scans Table and Blob state without changing either service.

## Technology stack

| Area | Technology |
|---|---|
| Runtime | .NET SDK 10, C# |
| Functions | Azure Functions v4, .NET isolated worker |
| Storage | Azure Storage Queues, Blobs, and Tables |
| Local storage | Azurite in Docker Compose |
| Authentication | HS256 JWT validation with `Microsoft.IdentityModel.JsonWebTokens` |
| Testing | NUnit, NUnit3TestAdapter, Microsoft.NET.Test.Sdk, Moq |
| Development | PowerShell, Docker Desktop, Azure Functions Core Tools v4 |

The repository currently references these principal package versions:

- `Microsoft.Azure.Functions.Worker` 2.52.0
- `Microsoft.Azure.Functions.Worker.Extensions.Storage.Queues` 5.5.6
- `Microsoft.Azure.Functions.Worker.Sdk` 2.0.7
- `Azure.Storage.Queues` 12.24.0
- `Azure.Storage.Blobs` 12.24.0
- `Azure.Data.Tables` 12.11.0
- `Microsoft.IdentityModel.JsonWebTokens` 8.3.1
- `NUnit` 4.4.0
- `NUnit3TestAdapter` 5.1.0
- `Microsoft.NET.Test.Sdk` 17.10.0
- `Moq` 4.20.72

GitHub Actions uses .NET `10.0.x` and Azure Functions Core Tools `4.17.0` for its integration job. Docker Compose uses the official `mcr.microsoft.com/azure-storage/azurite` image without a repository-pinned image tag.

## Prerequisites

For the complete local workflow on Windows, install or make available:

- .NET 10 SDK
- Docker Desktop with a running Linux-container daemon
- Azure Functions Core Tools v4
- Git
- PowerShell

Visual Studio Code and the recommended extensions in `.vscode/extensions.json` are optional:

- Azure Functions (`ms-azuretools.vscode-azurefunctions`)
- C# Dev Kit (`ms-dotnettools.csdevkit`)
- Container Tools (`ms-azuretools.vscode-containers`)
- Azurite (`Azurite.azurite`)

Verify the tools from the repository root:

```powershell
dotnet --version
func --version
docker --version
docker compose version
```

No Azure sign-in is required.

## Local configuration

The tracked example is `src/ReportFunctions/local.settings.json.example`. Create the ignored local settings file from that example, then replace the signing-key placeholder with a local development key of at least 32 bytes:

```powershell
Copy-Item .\src\ReportFunctions\local.settings.json.example .\src\ReportFunctions\local.settings.json
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

Set the generated value as `Authentication__SigningKey` in the ignored local settings file. The relevant local values are:

```text
AzureWebJobsStorage=UseDevelopmentStorage=true
FUNCTIONS_WORKER_RUNTIME=dotnet-isolated
ReportStorage__ConnectionString=UseDevelopmentStorage=true
ReportStorage__ContainerName=reports
ReportStatusStorage__ConnectionString=UseDevelopmentStorage=true
ReportStatusStorage__TableName=reportstatuses
Authentication__Issuer=AzureServerlessReportGenerator.Local
Authentication__Audience=AzureServerlessReportGenerator.Api
Authentication__SigningKey=<local-key-with-at-least-32-bytes>
```

Do not commit `local.settings.json`, signing keys, tokens, generated reports, or test output. The application does not print the signing key or connection strings.

## Start Azurite

From the repository root:

```powershell
docker compose -f .\infrastructure\docker-compose.yml up -d
docker compose -f .\infrastructure\docker-compose.yml ps
```

Azurite exposes the local services on:

- Blob Storage: `127.0.0.1:10000`
- Queue Storage: `127.0.0.1:10001`
- Table Storage: `127.0.0.1:10002`

To inspect logs:

```powershell
docker compose -f .\infrastructure\docker-compose.yml logs -f azurite
```

## Run the Functions host

With Azurite running, start the host from a second PowerShell window:

```powershell
Set-Location .\src\ReportFunctions
func start --verbose
```

The local HTTP base URL is `http://localhost:7071` unless Core Tools selects another port.

Check the anonymous health endpoint:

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

## API

All report endpoints require a valid JWT Bearer token. The health endpoint is anonymous.

### `GET /api/health`

Returns HTTP `200` without authentication:

```json
{
  "status": "Healthy",
  "application": "AzureServerlessReportGenerator",
  "runtime": ".NET 10"
}
```

### `POST /api/reports`

Creates a report request. The supported report type is `Sales`.

Request:

```http
POST /api/reports
Authorization: Bearer <token>
Content-Type: application/json
```

```json
{
  "reportType": "Sales"
}
```

Successful response: HTTP `202 Accepted`.

```json
{
  "id": "<report-id>",
  "reportType": "Sales",
  "status": "Pending",
  "createdAt": "<timestamp>"
}
```

Relevant failure responses:

- `400 Bad Request` for invalid JSON, a missing report type, or a report type longer than 100 characters.
- `401 Unauthorized` when the JWT is missing or invalid.
- `500 Internal Server Error` when queue submission fails.
- `503 Service Unavailable` when a confirmed queue rejection cannot be persisted as `SubmissionFailed`.

### `GET /api/reports/{id}`

Returns the authenticated owner’s report status. Cross-owner and ownerless legacy records are treated as not found.

Successful response: HTTP `200 OK`.

```json
{
  "id": "<report-id>",
  "reportType": "Sales",
  "status": "Completed",
  "fileName": "report-<report-id>.csv",
  "contentType": "text/csv; charset=utf-8",
  "contentLength": 1234,
  "createdAt": "<timestamp>",
  "startedAt": "<timestamp>",
  "completedAt": "<timestamp>",
  "failureCode": null
}
```

Relevant responses:

- `400 Bad Request` for an invalid or empty report ID.
- `401 Unauthorized` when the JWT is missing or invalid.
- `404 Not Found` when the report does not exist or belongs to another owner.
- `503 Service Unavailable` when Table Storage cannot be read.

### `GET /api/reports/{id}/download`

Streams the completed CSV as an attachment. The status record is checked before Blob access, and the authenticated owner is required.

```http
GET /api/reports/<report-id>/download
Authorization: Bearer <token>
```

Successful response: HTTP `200 OK`, content type `text/csv; charset=utf-8`, attachment name `report-<report-id>.csv`.

Relevant responses:

- `400 Bad Request` for an invalid or empty report ID.
- `401 Unauthorized` when the JWT is missing or invalid.
- `404 Not Found` when the report is missing, belongs to another owner, or the completed Blob is missing.
- `409 Conflict` while the report is `Pending` or `Processing` (`Report is not ready.`), or when it is `Failed`/`SubmissionFailed` (`Report is not available.`).
- `503 Service Unavailable` when the completed storage reference is invalid or storage is unavailable.

## Generate a local JWT

The application uses local HS256 JWT validation with the configured issuer, audience, signing key, expiration, and exact `sub` claim. For a quick local demonstration, set the values in the current PowerShell session and use this helper:

```powershell
$env:Authentication__Issuer = "AzureServerlessReportGenerator.Local"
$env:Authentication__Audience = "AzureServerlessReportGenerator.Api"
$env:Authentication__SigningKey = "<same-local-key-used-by-the-Functions-host>"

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

Use a development-only key. Never place a real production signing key in source control or in the tracked example file.

## End-to-end local demonstration

After starting Azurite and the Functions host:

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

for ($attempt = 0; $attempt -lt 60; $attempt++) {
    $status = Invoke-RestMethod `
        -Method Get `
        -Uri "http://localhost:7071/api/reports/$reportId" `
        -Headers $headers

    if ($status.status -in @('Completed', 'Failed', 'SubmissionFailed')) {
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

To demonstrate owner isolation, use `$otherToken` for the status and download requests. Both requests should return HTTP `404`:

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

## Reliability and security

### Queue processing

- Queue messages use Base64 encoding through both the Azure Storage Queue client and `host.json`.
- A report is claimed with a 45-second application-level Table lease protected by an ETag.
- An active lease prevents a competing worker from processing the same report.
- An expired lease may be reclaimed by a later delivery.
- Completion requires the current lease ID and an unexpired lease.
- Queue failures are retried with the configured 60-second visibility delay.
- After five dequeues, Azure Functions routes the message to `report-jobs-poison`.
- Poison handling marks eligible reports as `Failed` while preserving completed, already-failed, submission-failed, and actively leased records.
- Reprocessing the same report overwrites the same deterministic Blob name rather than creating duplicate report files.

### Authentication and ownership

- `POST /api/reports`, `GET /api/reports/{id}`, and the download endpoint require JWT authentication.
- `GET /api/health` remains anonymous.
- The validated JWT `sub` claim is stored as the report owner.
- Status lookup is owner-scoped before Blob access.
- Blob references are validated against the deterministic container and Blob-name contract.
- The application does not expose SAS URLs or raw Blob URIs through the public API.

### Logging

Structured logs use stable EventIds, report correlation, processing attempt counts, processing duration, and allowlisted exception metadata. Application logs avoid tokens, keys, connection strings, owner IDs, queue bodies, report contents, raw exception messages, and stack traces.

## Reconciliation CLI

The reconciliation tool is local-only, manually invoked, and **detection-only**. It independently scans the configured Table partition and Blob container and reports findings such as:

- stale `Pending` records;
- expired processing leases;
- invalid, missing, or mismatched completed Blob references;
- non-completed reports with deterministic Blobs;
- orphan or unknown-named Blobs;
- unreadable Table records;
- incomplete storage inspection.

It does not update Table records, enqueue messages, regenerate reports, delete Blobs, or repair data.

Run it from the repository root with Azurite running:

```powershell
dotnet run --project .\src\ReportReconciliationTool --
dotnet run --project .\src\ReportReconciliationTool -- --json
dotnet run --project .\src\ReportReconciliationTool -- --pending-age-minutes 30
```

Exit codes:

- `0`: complete scan, whether or not findings exist;
- `1`: configuration or operational failure;
- `2`: incomplete scan or cancellation.

Environment variables take precedence over values loaded from the ignored `src/ReportFunctions/local.settings.json`. The tool also supports:

```text
ReportStorage__ConnectionString
ReportStorage__ContainerName
ReportStatusStorage__ConnectionString
ReportStatusStorage__TableName
Reconciliation__PendingAgeThresholdMinutes
```

Incomplete Table or Blob enumeration suppresses conclusions that cannot be proven safely. The tool never assumes that a missing queue message, missing Blob, or orphan is proven when the relevant scan is incomplete.

## Build and test

From the repository root:

```powershell
dotnet restore .\AzureServerlessReportGenerator.sln
dotnet build .\AzureServerlessReportGenerator.sln --configuration Release --no-restore
```

Run the unit and non-integration tests:

```powershell
dotnet test .\AzureServerlessReportGenerator.sln `
    --configuration Release `
    --no-build `
    --filter "Category!=Integration"
```

Run all tests, including integration tests:

```powershell
dotnet test .\AzureServerlessReportGenerator.sln `
    --configuration Release `
    --no-build
```

Integration tests use Azurite. The isolated end-to-end test additionally requires Docker and Azure Functions Core Tools v4. When local infrastructure is unavailable, integration tests may report visible skips. GitHub Actions treats skipped or incomplete integration results as a CI failure through strict TRX validation.

The CI workflow has two independent concerns:

- a build/unit-test job that does not depend on Docker;
- an Azurite integration job that starts Docker, verifies the three storage services, runs the integration category, validates the TRX result, and cleans up with `always()` steps.

## Latest local verification

At the latest local verification on **December 19, 2026**:

- Release restore completed, with an environmental `NU1900` warning because NuGet vulnerability metadata was unavailable.
- Release build succeeded with 0 errors.
- Non-integration tests: **241 passed, 0 failed, 0 skipped**.
- Full suite: **241 passed, 0 failed, 32 skipped, 273 total**.
- The 32 skipped tests are Docker/Azurite-dependent integration tests; they were not counted as passed.
- GitHub Actions has not yet run successfully for this verification.
- Azure deployment and provisioning have not been performed or tested.

The integration suite contains 32 tests and CI requires exactly 32 executed and passed integration results. A successful local full-suite result requires the Docker daemon and the required local services to be available.

## Stop local services

Stop the Functions host with `Ctrl+C`, then stop Azurite:

```powershell
docker compose -f .\infrastructure\docker-compose.yml down
```

Use `down -v` only when you also want to remove the local Azurite volume and its data:

```powershell
docker compose -f .\infrastructure\docker-compose.yml down -v
```

## Known limitations

- The project is local-only and has not been deployed to Azure.
- The local JWT design is intentionally scoped to this demonstration; it is not a production identity-provider or key-rotation solution.
- Queue and Table operations are not transactional. The reconciliation CLI detects inconsistencies but does not automatically repair them.
- The current report generator supports the `Sales` report type.
- Full integration verification depends on a running Docker daemon and has not been completed in the latest local environment.
- The CI integration-test count is intentionally strict and must be updated when the integration test set changes.

## Repository layout

```text
.github/workflows/ci.yml              GitHub Actions build, unit, and integration workflow
infrastructure/docker-compose.yml    Local Azurite services
src/ReportFunctions/                  Azure Functions application
src/ReportReconciliationTool/         Read-only reconciliation CLI
tests/ReportFunctions.Tests/          Unit, integration, and end-to-end tests
```

## Local-only and cost statement

This project currently runs locally only. It does not require an Azure subscription, Azure credentials, a real storage account, paid services, deployment commands, or provisioned cloud infrastructure. Do not run `azd up` or Azure provisioning commands for this project.
