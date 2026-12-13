using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ReportFunctions.Security;

namespace ReportFunctions.Tests;

internal static class AuthenticationTestSupport
{
    public const string Issuer = "AzureServerlessReportGenerator.Tests";
    public const string Audience = "AzureServerlessReportGenerator.Tests.Api";
    public const string SigningKey = "phase-2-6-test-signing-key-at-least-32-bytes";

    public static TestFunctionContext Authenticated(string subject)
    {
        var context = new TestFunctionContext();
        AuthenticatedIdentityAccessor.Set(
            context,
            new AuthenticatedIdentity(
                subject,
                new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(AuthenticatedIdentity.SubjectClaimType, subject)
                ],
                "Test"))));
        return context;
    }

    public static TestFunctionContext Anonymous() => new();

    public static string CreateRawToken(
        string payloadJson,
        string? signingKey = null,
        string headerJson = "{\"alg\":\"HS256\",\"typ\":\"JWT\"}")
    {
        var encodedHeader = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var encodedPayload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        var signingInput = $"{encodedHeader}.{encodedPayload}";
        using var hmac = new System.Security.Cryptography.HMACSHA256(
            Encoding.UTF8.GetBytes(signingKey ?? SigningKey));
        var signature = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{signature}";
    }

    public static string CreateUnsignedToken(string payloadJson)
    {
        const string headerJson = "{\"alg\":\"none\",\"typ\":\"JWT\"}";
        return $"{Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson))}.{Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson))}.";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string CreateToken(
        string subject,
        DateTimeOffset? expires = null,
        DateTimeOffset? notBefore = null,
        string? issuer = null,
        string? audience = null,
        string? signingKey = null,
        string algorithm = SecurityAlgorithms.HmacSha256)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(
            [
                new Claim(AuthenticatedIdentity.SubjectClaimType, subject)
            ]),
            Issuer = issuer ?? Issuer,
            Audience = audience ?? Audience,
            Expires = (expires ?? DateTimeOffset.UtcNow.AddMinutes(10)).UtcDateTime,
            NotBefore = (notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-1)).UtcDateTime,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey ?? SigningKey)),
                algorithm)
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}

internal sealed class TestFunctionContext : FunctionContext
{
    public TestFunctionContext(string functionName = "TestFunction", string triggerType = "httpTrigger")
    {
        FunctionDefinition = new TestFunctionDefinition(functionName, triggerType);
    }
    public override string InvocationId { get; } = Guid.NewGuid().ToString("N");

    public override string FunctionId { get; } = "TestFunction";

    public override TraceContext TraceContext => null!;

    public override BindingContext BindingContext => null!;

    public override RetryContext RetryContext => null!;

    public override IServiceProvider InstanceServices { get; set; } = null!;

    public override FunctionDefinition FunctionDefinition { get; }

    public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();

    public override IInvocationFeatures Features => null!;
}





internal sealed class TestFunctionDefinition : FunctionDefinition
{
    public TestFunctionDefinition(string name, string triggerType)
    {
        Name = name;
        InputBindings = ImmutableDictionary<string, BindingMetadata>.Empty.Add(
            "trigger",
            new TestBindingMetadata("trigger", triggerType));
    }

    public override ImmutableArray<FunctionParameter> Parameters => [];
    public override string PathToAssembly => string.Empty;
    public override string EntryPoint => string.Empty;
    public override string Id => Name;
    public override string Name { get; }
    public override IImmutableDictionary<string, BindingMetadata> InputBindings { get; }
    public override IImmutableDictionary<string, BindingMetadata> OutputBindings => ImmutableDictionary<string, BindingMetadata>.Empty;
}

internal sealed class TestBindingMetadata : BindingMetadata
{
    public TestBindingMetadata(string name, string type)
    {
        Name = name;
        Type = type;
    }

    public override string Name { get; }
    public override string Type { get; }
    public override BindingDirection Direction => BindingDirection.In;
}
