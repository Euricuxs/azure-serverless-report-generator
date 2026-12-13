using NUnit.Framework;
using ReportFunctions.Security;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class AuthenticatedIdentityAccessorTests
{
    [Test]
    public void TryGet_WhenIdentityIsStored_ReturnsTheValidatedIdentity()
    {
        var context = AuthenticationTestSupport.Authenticated("user-a");

        Assert.Multiple(() =>
        {
            Assert.That(AuthenticatedIdentityAccessor.TryGet(context, out var identity), Is.True);
            Assert.That(identity!.Subject, Is.EqualTo("user-a"));
        });
    }

    [Test]
    public void TryGet_WhenIdentityIsMissingFailsClosed()
    {
        var context = AuthenticationTestSupport.Anonymous();

        Assert.Multiple(() =>
        {
            Assert.That(AuthenticatedIdentityAccessor.TryGet(context, out var identity), Is.False);
            Assert.That(identity, Is.Null);
        });
    }
}

