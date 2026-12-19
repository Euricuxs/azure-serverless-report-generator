using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Security;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class JwtAuthenticationMiddlewareTests
{
    [Test]
    public void ShouldAuthenticate_ProtectsNonHealthHttpFunctions()
    {
        Assert.That(
            JwtAuthenticationMiddleware.ShouldAuthenticate(new TestFunctionContext("SubmitReport", "httpTrigger")),
            Is.True);
    }

    [Test]
    public void ShouldAuthenticate_ExcludesOnlyHealthCheck()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                JwtAuthenticationMiddleware.ShouldAuthenticate(new TestFunctionContext("HealthCheck", "httpTrigger")),
                Is.False);
            Assert.That(
                JwtAuthenticationMiddleware.ShouldAuthenticate(new TestFunctionContext("OtherHealthCheck", "httpTrigger")),
                Is.True);
        });
    }

    [Test]
    public void ShouldAuthenticate_SkipsQueueTriggers()
    {
        Assert.That(
            JwtAuthenticationMiddleware.ShouldAuthenticate(new TestFunctionContext("ProcessReportJob", "queueTrigger")),
            Is.False);
    }

    [Test]
    public async Task ValidateToken_WithValidHs256TokenReturnsIdentity()
    {
        var identity = await ValidateAsync(AuthenticationTestSupport.CreateToken("user-a"));

        Assert.That(identity!.Subject, Is.EqualTo("user-a"));
    }

    [Test]
    public async Task ValidateToken_WithExpiredTokenRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateToken(
            "user-a",
            expires: DateTimeOffset.UtcNow.AddMinutes(-2))), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithNotYetValidTokenRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateToken(
            "user-a",
            notBefore: DateTimeOffset.UtcNow.AddMinutes(2))), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithWrongIssuerRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateToken("user-a", issuer: "wrong-issuer")), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithWrongAudienceRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateToken("user-a", audience: "wrong-audience")), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithInvalidSignatureRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateToken(
            "user-a",
            signingKey: "different-signing-key-at-least-32-bytes-long")), Is.Null);
    }

    [TestCase("HS384")]
    [TestCase("HS512")]
    public async Task ValidateToken_WithNonHs256AlgorithmRejects(string algorithm)
    {
        var signingKey = new string('k', algorithm == "HS512" ? 64 : 48);
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateToken("user-a", signingKey: signingKey, algorithm: algorithm)), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithUnsignedTokenRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateUnsignedToken(CreatePayload("user-a"))), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithMissingSubjectRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateRawToken(CreatePayloadWithoutSubject())), Is.Null);
    }

    [TestCase("")]
    [TestCase("   ")]
    public async Task ValidateToken_WithEmptyOrWhitespaceSubjectRejects(string subject)
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateRawToken(CreatePayload(subject))), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithControlCharacterSubjectRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateRawToken(CreatePayload("user\u0001"))), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithOverlongSubjectRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateRawToken(
            CreatePayload(new string('x', AuthenticatedIdentity.MaximumSubjectLength + 1)))), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithDuplicateSubjectPropertiesRejects()
    {
        var payload = CreatePayloadWithDuplicateSubject("user-a", "user-b");
        var token = AuthenticationTestSupport.CreateRawToken(payload);

        Assert.Multiple(() =>
        {
            Assert.That(JwtAuthenticationMiddleware.HasExactlyOneTopLevelSubjectProperty(token), Is.False);
        });
        Assert.That(await ValidateAsync(token), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithDuplicateEqualSubjectPropertiesRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateRawToken(
            CreatePayloadWithDuplicateSubject("user-a", "user-a"))), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithInvalidBase64UrlCharacterRejects()
    {
        var token = AuthenticationTestSupport.CreateRawToken(CreatePayload("user-a"));
        var segments = token.Split('.');

        Assert.That(await ValidateAsync($"{segments[0]}.abc$.{segments[2]}"), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithWhitespaceInPayloadSegmentRejects()
    {
        var token = AuthenticationTestSupport.CreateRawToken(CreatePayload("user-a"));
        var segments = token.Split('.');

        Assert.That(await ValidateAsync($"{segments[0]}.{segments[1]} .{segments[2]}"), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithPayloadLengthModuloFourEqualToOneRejects()
    {
        var token = AuthenticationTestSupport.CreateRawToken(CreatePayload("user-a"));
        var segments = token.Split('.');

        Assert.That(await ValidateAsync($"{segments[0]}.A.{segments[2]}"), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithMalformedHeaderSegmentRejects()
    {
        var token = AuthenticationTestSupport.CreateRawToken(
            CreatePayload("user-a"),
            headerJson: "not-json");

        Assert.That(await ValidateAsync(token), Is.Null);
    }
    [Test]
    public async Task ValidateToken_WithMalformedJwtPayloadRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateRawToken("{")), Is.Null);
    }

    [Test]
    public async Task ValidateToken_WithMalformedJsonPayloadRejects()
    {
        Assert.That(await ValidateAsync(AuthenticationTestSupport.CreateRawToken("not-json")), Is.Null);
    }

    [Test]
    public void Constructor_RejectsInvalidAuthenticationConfiguration()
    {
        Assert.Throws<InvalidOperationException>(() => CreateMiddleware("short"));
    }

    private static Task<AuthenticatedIdentity?> ValidateAsync(string token, string? signingKey = null) =>
        CreateMiddleware(signingKey).ValidateTokenAsync(token);

    private static JwtAuthenticationMiddleware CreateMiddleware(string? signingKey = null) =>
        new(
            Options.Create(new AuthenticationOptions
            {
                Issuer = AuthenticationTestSupport.Issuer,
                Audience = AuthenticationTestSupport.Audience,
                SigningKey = signingKey ?? AuthenticationTestSupport.SigningKey
            }),
            NullLogger<JwtAuthenticationMiddleware>.Instance);

    private static string CreatePayload(string subject)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return $"{{\"iss\":{JsonSerializer.Serialize(AuthenticationTestSupport.Issuer)},\"aud\":{JsonSerializer.Serialize(AuthenticationTestSupport.Audience)},\"sub\":{JsonSerializer.Serialize(subject)},\"nbf\":{now - 60},\"exp\":{now + 600}}}";
    }

    private static string CreatePayloadWithoutSubject()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return $"{{\"iss\":{JsonSerializer.Serialize(AuthenticationTestSupport.Issuer)},\"aud\":{JsonSerializer.Serialize(AuthenticationTestSupport.Audience)},\"nbf\":{now - 60},\"exp\":{now + 600}}}";
    }

    private static string CreatePayloadWithDuplicateSubject(string first, string second)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return $"{{\"iss\":{JsonSerializer.Serialize(AuthenticationTestSupport.Issuer)},\"aud\":{JsonSerializer.Serialize(AuthenticationTestSupport.Audience)},\"sub\":{JsonSerializer.Serialize(first)},\"sub\":{JsonSerializer.Serialize(second)},\"nbf\":{now - 60},\"exp\":{now + 600}}}";
    }}
