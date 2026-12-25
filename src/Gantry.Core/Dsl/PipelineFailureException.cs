namespace Gantry.Core.Dsl;

/// <summary>Reports a deliberate pipeline failure to the operator.</summary>
/// <remarks>All fields are public diagnostics. Never include secret values, raw output or exception text.</remarks>
public sealed class PipelineFailureException : Exception
{
    public PipelineFailureException(string code, string safeMessage, string? suggestion = null) : base(safeMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (code.Length > 80 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("Expected a short diagnostic identifier.", nameof(code));
        Validate(safeMessage, nameof(safeMessage));
        if (suggestion is not null)
            Validate(suggestion, nameof(suggestion));
        Code = code;
        Suggestion = suggestion;
    }

    public string Code { get; }
    public string? Suggestion { get; }

    private static void Validate(string value, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        if (value.Length > 1024 || value.Any(char.IsControl))
            throw new ArgumentException("Expected a single line of public diagnostic text.", parameter);
    }
}
