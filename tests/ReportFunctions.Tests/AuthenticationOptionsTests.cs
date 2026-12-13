using NUnit.Framework;
using ReportFunctions.Configuration;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class AuthenticationOptionsTests
{
    [Test]
    public void Validate_WithMissingIssuerReportsAnError()
    {
        var errors = AuthenticationOptions.Validate(new AuthenticationOptions
        {
            Audience = "audience",
            SigningKey = AuthenticationTestSupport.SigningKey
        });

        Assert.That(errors, Has.Some.Contains("issuer"));
    }

    [Test]
    public void Validate_WithMissingAudienceReportsAnError()
    {
        var errors = AuthenticationOptions.Validate(new AuthenticationOptions
        {
            Issuer = "issuer",
            SigningKey = AuthenticationTestSupport.SigningKey
        });

        Assert.That(errors, Has.Some.Contains("audience"));
    }

    [Test]
    public void Validate_WithShortSigningKeyReportsAnErrorWithoutEchoingTheKey()
    {
        const string secret = "short-secret";
        var errors = AuthenticationOptions.Validate(new AuthenticationOptions
        {
            Issuer = "issuer",
            Audience = "audience",
            SigningKey = secret
        });

        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Some.Contains("signing key"));
            Assert.That(string.Join(" ", errors), Does.Not.Contain(secret));
        });
    }

    [Test]
    public void Validate_WithCompleteConfigurationSucceeds()
    {
        var errors = AuthenticationOptions.Validate(new AuthenticationOptions
        {
            Issuer = AuthenticationTestSupport.Issuer,
            Audience = AuthenticationTestSupport.Audience,
            SigningKey = AuthenticationTestSupport.SigningKey
        });

        Assert.That(errors, Is.Empty);
    }
}

