using System.Security.Claims;

namespace ReportFunctions.Security;

public sealed record AuthenticatedIdentity(string Subject, ClaimsPrincipal Principal)
{
    public const string SubjectClaimType = "sub";
    public const int MaximumSubjectLength = 200;
}

