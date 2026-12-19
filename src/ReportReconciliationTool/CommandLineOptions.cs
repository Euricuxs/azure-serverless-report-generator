using System.Globalization;

namespace ReportReconciliationTool;

internal sealed class CommandLineOptions
{
    public const string Usage = "Usage: dotnet run --project src/ReportReconciliationTool [--json] [--pending-age-minutes <positive-number>]";

    public bool Json { get; private init; }

    public bool ShowHelp { get; private init; }

    public TimeSpan? PendingAgeThreshold { get; private init; }

    public static CommandLineOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var json = false;
        var help = false;
        TimeSpan? threshold = null;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--json":
                    json = true;
                    break;
                case "--help":
                case "-h":
                    help = true;
                    break;
                case "--pending-age-minutes":
                    if (index + 1 >= args.Length ||
                        !double.TryParse(args[++index], NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) ||
                        minutes <= 0)
                    {
                        throw new ArgumentException("The pending age threshold must be a positive number of minutes.");
                    }

                    threshold = TimeSpan.FromMinutes(minutes);
                    break;
                default:
                    throw new ArgumentException("An unsupported command-line option was provided.");
            }
        }

        return new CommandLineOptions
        {
            Json = json,
            ShowHelp = help,
            PendingAgeThreshold = threshold
        };
    }
}
