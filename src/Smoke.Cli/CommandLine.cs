using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Numerics;

namespace Smoke.Cli;

/// <summary>Option parsing and report output shared by every command.</summary>
internal static class CommandLine
{
    /// <summary>Creates a numeric option that reads the same text on every machine, whatever its culture.</summary>
    public static Option<T> Number<T>(string name, T fallback, string description, T? minimum = null)
        where T : struct, INumber<T> => new(name)
        {
            Description = description,
            DefaultValueFactory = _ => fallback,
            CustomParser = result => Parse(result, minimum)
        };

    /// <summary>Creates a numeric option without a default value.</summary>
    public static Option<T?> OptionalNumber<T>(string name, string description, T? minimum = null)
        where T : struct, INumber<T> => new(name)
        {
            Description = description,
            CustomParser = result => Parse(result, minimum)
        };

    private static T Parse<T>(ArgumentResult result, T? minimum) where T : struct, INumber<T>
    {
        var text = result.Tokens.Count == 1 ? result.Tokens[0].Value : "";
        if (T.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            T.IsFinite(value) && (minimum is not { } lowest || value >= lowest))
            return value;

        var range = minimum is { } bound ? $" of at least {bound.ToString(null, CultureInfo.InvariantCulture)}" : "";
        result.AddError($"'{text}' is not a valid number{range}.");
        return default;
    }

    public static void WriteOutput(string json, string? outPath)
    {
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var full = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json);
        }
        Console.WriteLine(json);
    }
}
