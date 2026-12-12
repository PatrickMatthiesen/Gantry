namespace Gantry.Core.Model;

internal static class RunAsAccount
{
    public static bool IsValid(string? user) =>
        !string.IsNullOrEmpty(user) && (char.IsAsciiLetterOrDigit(user[0]) || user[0] == '_') &&
        user.All(character => char.IsAsciiLetterOrDigit(character) ||
            character is '_' or '-' or '.' or '@' or '\\' or '$');

    public static void Validate(string user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IsValid(user))
            throw new ArgumentException("Specify a Linux account name, such as 'appuser'. Numeric sudo IDs are unsupported.",
                nameof(user));
    }
}
