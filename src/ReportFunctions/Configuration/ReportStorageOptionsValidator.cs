using Microsoft.Extensions.Options;

namespace ReportFunctions.Configuration;

public sealed class ReportStorageOptionsValidator : IValidateOptions<ReportStorageOptions>
{
    public ValidateOptionsResult Validate(string? name, ReportStorageOptions options)
    {
        var errors = ReportStorageOptions.Validate(options);

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }
}
