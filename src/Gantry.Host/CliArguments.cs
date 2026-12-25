namespace Gantry.Host;

internal static class CliArguments
{
    public static bool RequestsJson(string[] args)
    {
        var json = false;
        for (var index = 1; index < args.Length && args[index] != "--"; index++)
        {
            var argument = args[index];
            if (argument == "--json")
            {
                json = index + 1 == args.Length ||
                    !args[index + 1].Equals("false", StringComparison.OrdinalIgnoreCase);
            }
            else if (InlineValue(argument, "--json") is { } value)
            {
                if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
                    json = true;
                else if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
                    json = false;
            }
        }
        return json;
    }

    public static string? InlineValue(string argument, string option) =>
        argument.Length > option.Length &&
        argument[option.Length] is '=' or ':' &&
        argument.StartsWith(option, StringComparison.Ordinal)
            ? argument[(option.Length + 1)..]
            : null;
}
