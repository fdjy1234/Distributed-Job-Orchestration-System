using System.Text.RegularExpressions;

namespace SkiJobControl.Console.Services;

/// <summary>Shared identifier rules for node and job ids accepted from REST and gRPC clients.</summary>
public static partial class Identifiers
{
    public const string Pattern = "^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$";
    public const string ErrorMessage = "Must be 1-128 characters: letters, digits, '_', '.', ':' or '-', starting with a letter or digit.";

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    public static bool IsValid(string? value) => value is not null && IdRegex().IsMatch(value);
}
