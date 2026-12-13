using System.Text;

namespace ReportFunctions.Configuration;

public sealed class AuthenticationOptions
{
    public const string SectionName = "Authentication";
    public const int MinimumSigningKeyBytes = 32;

    public string Issuer { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    public string SigningKey { get; set; } = string.Empty;

    public static IReadOnlyList<string> Validate(AuthenticationOptions? options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.Issuer))
        {
            errors.Add("Authentication issuer is required.");
        }

        if (string.IsNullOrWhiteSpace(options.Audience))
        {
            errors.Add("Authentication audience is required.");
        }

        if (string.IsNullOrWhiteSpace(options.SigningKey))
        {
            errors.Add("Authentication signing key is required.");
        }
        else if (Encoding.UTF8.GetByteCount(options.SigningKey) < MinimumSigningKeyBytes)
        {
            errors.Add($"Authentication signing key must contain at least {MinimumSigningKeyBytes} bytes of key material.");
        }

        return errors;
    }
}

