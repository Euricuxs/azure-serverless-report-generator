using Microsoft.Extensions.Options;

namespace ReportFunctions.Configuration;

public sealed class ReportStatusStorageOptionsValidator : IValidateOptions<ReportStatusStorageOptions>
{
    public ValidateOptionsResult Validate(string? name, ReportStatusStorageOptions options)
    {
        var errors = ReportStatusStorageOptions.Validate(options);

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }
}