using Microsoft.Azure.Functions.Worker;

namespace ReportFunctions.Security;

public static class AuthenticatedIdentityAccessor
{
    private static readonly object ItemsKey = new();

    public static void Set(FunctionContext context, AuthenticatedIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(identity);
        context.Items[ItemsKey] = identity;
    }

    public static bool TryGet(FunctionContext context, out AuthenticatedIdentity? identity)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Items.TryGetValue(ItemsKey, out var value) &&
            value is AuthenticatedIdentity authenticatedIdentity &&
            IsValid(authenticatedIdentity))
        {
            identity = authenticatedIdentity;
            return true;
        }

        identity = null;
        return false;
    }

    private static bool IsValid(AuthenticatedIdentity identity) =>
        identity.Principal.Identity?.IsAuthenticated == true &&
        !string.IsNullOrWhiteSpace(identity.Subject) &&
        identity.Subject.Length <= AuthenticatedIdentity.MaximumSubjectLength &&
        string.Equals(identity.Subject, identity.Subject.Trim(), StringComparison.Ordinal) &&
        !identity.Subject.Any(char.IsControl) &&
        identity.Principal.Claims.Count(claim =>
            string.Equals(claim.Type, AuthenticatedIdentity.SubjectClaimType, StringComparison.Ordinal)) == 1 &&
        identity.Principal.Claims.Any(claim =>
            string.Equals(claim.Type, AuthenticatedIdentity.SubjectClaimType, StringComparison.Ordinal) &&
            string.Equals(claim.Value, identity.Subject, StringComparison.Ordinal));
}

