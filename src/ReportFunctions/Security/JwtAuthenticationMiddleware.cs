using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ReportFunctions.Configuration;
using ReportFunctions.Logging;

namespace ReportFunctions.Security;

public sealed class JwtAuthenticationMiddleware : IFunctionsWorkerMiddleware
{
    public const string HealthCheckFunctionName = "HealthCheck";
    public const string BearerScheme = "Bearer";
    public const string UnauthorizedError = "Authentication is required.";
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    private readonly JsonWebTokenHandler tokenHandler;
    private readonly TokenValidationParameters validationParameters;
    private readonly ILogger<JwtAuthenticationMiddleware> logger;

    public JwtAuthenticationMiddleware(
        IOptions<AuthenticationOptions> options,
        ILogger<JwtAuthenticationMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        var validationErrors = AuthenticationOptions.Validate(options.Value);
        if (validationErrors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", validationErrors));
        }

        tokenHandler = new JsonWebTokenHandler
        {
            MapInboundClaims = false
        };
        this.logger = logger;
        validationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Value.SigningKey)),
            ValidateIssuer = true,
            ValidIssuer = options.Value.Issuer,
            ValidateAudience = true,
            ValidAudience = options.Value.Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = ClockSkew,
            NameClaimType = AuthenticatedIdentity.SubjectClaimType
        };
    }

    public static bool ShouldAuthenticate(FunctionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var isHttpTrigger = context.FunctionDefinition.InputBindings.Values.Any(binding =>
            string.Equals(binding.Type, "httpTrigger", StringComparison.OrdinalIgnoreCase));

        return isHttpTrigger &&
               !string.Equals(context.FunctionDefinition.Name, HealthCheckFunctionName, StringComparison.Ordinal);
    }

    public async Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var httpContext = context.GetHttpContext()
            ?? throw new InvalidOperationException("ASP.NET Core HttpContext was not available for an HTTP invocation.");

        if (!TryGetBearerToken(httpContext.Request, out var token))
        {
            Reject(context, httpContext);
            return;
        }

        var identity = await ValidateAsync(token);
        if (identity is null)
        {
            Reject(context, httpContext);
            return;
        }

        AuthenticatedIdentityAccessor.Set(context, identity);
        await next(context);
    }

    internal Task<AuthenticatedIdentity?> ValidateTokenAsync(string token) => ValidateAsync(token);

    private async Task<AuthenticatedIdentity?> ValidateAsync(string token)
    {
        try
        {
            if (!HasExactlyOneTopLevelSubjectProperty(token))
            {
                logger.LogDebug(
                    ReportLog.Events.AuthenticationValidationFailed,
                    "JWT validation rejected a request. Failure category {FailureCategory}.",
                    "MalformedToken");
                return null;
            }

            var validationResult = await tokenHandler.ValidateTokenAsync(token, validationParameters);
            if (!validationResult.IsValid || validationResult.ClaimsIdentity is null)
            {
                logger.LogDebug(
                    ReportLog.Events.AuthenticationValidationFailed,
                    "JWT validation rejected a request. Failure category {FailureCategory}.",
                    "TokenValidationFailed");
                return null;
            }

            var subjectClaims = validationResult.ClaimsIdentity.Claims
                .Where(claim => string.Equals(claim.Type, AuthenticatedIdentity.SubjectClaimType, StringComparison.Ordinal))
                .ToArray();

            if (subjectClaims.Length != 1)
            {
                logger.LogDebug(
                    ReportLog.Events.AuthenticationValidationFailed,
                    "JWT validation rejected a request. Failure category {FailureCategory}.",
                    "SubjectClaimCount");
                return null;
            }

            var subject = subjectClaims[0].Value;
            if (subjectClaims[0].ValueType != ClaimValueTypes.String || !IsValidSubject(subject))
            {
                logger.LogDebug(
                    ReportLog.Events.AuthenticationValidationFailed,
                    "JWT validation rejected a request. Failure category {FailureCategory}.",
                    "InvalidSubject");
                return null;
            }

            return new AuthenticatedIdentity(subject, new ClaimsPrincipal(validationResult.ClaimsIdentity));
        }
        catch (Exception exception)
        {
            logger.LogDebug(
                ReportLog.Events.AuthenticationValidationFailed,
                "JWT validation rejected a request. Exception type {ExceptionType}.",
                exception.GetType().Name);
            return null;
        }
    }
    internal static bool HasExactlyOneTopLevelSubjectProperty(string token)
    {
        var segments = token.Split('.');
        if (segments.Length != 3 || !TryDecodeBase64Url(segments[1], out var payloadBytes))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadBytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var subjectCount = document.RootElement.EnumerateObject()
                .Count(property => string.Equals(
                    property.Name,
                    AuthenticatedIdentity.SubjectClaimType,
                    StringComparison.Ordinal));

            return subjectCount == 1;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryDecodeBase64Url(string value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(value) || value.Length % 4 == 1 ||
            value.Any(character =>
                !(character is >= 'A' and <= 'Z') &&
                !(character is >= 'a' and <= 'z') &&
                !(character is >= '0' and <= '9') &&
                character is not '-' and not '_'))
        {
            return false;
        }

        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');

        try
        {
            bytes = Convert.FromBase64String(base64);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryGetBearerToken(HttpRequest request, out string token)
    {
        token = string.Empty;
        var authorization = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authorization))
        {
            return false;
        }

        var separator = authorization.IndexOf(' ');
        if (separator <= 0 ||
            !string.Equals(authorization[..separator], BearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        token = authorization[(separator + 1)..].Trim();
        return token.Length > 0 && token.IndexOf(' ') < 0 && token.IndexOf('\t') < 0;
    }

    private static bool IsValidSubject(string subject) =>
        !string.IsNullOrWhiteSpace(subject) &&
        subject.Length <= AuthenticatedIdentity.MaximumSubjectLength &&
        string.Equals(subject, subject.Trim(), StringComparison.Ordinal) &&
        !subject.Any(char.IsControl);

    private static void Reject(FunctionContext context, HttpContext httpContext)
    {
        httpContext.Response.Headers.WWWAuthenticate = BearerScheme;
        context.GetInvocationResult().Value = new UnauthorizedObjectResult(new
        {
            error = UnauthorizedError
        });
    }
}
