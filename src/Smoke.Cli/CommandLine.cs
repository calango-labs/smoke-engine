using Smoke.Assets;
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

    /// <summary>The <c>--lods</c> option of every command that adds levels of detail.</summary>
    public static Option<LodTarget[]> Lods(string description) => new("--lods")
    {
        Description = description + ". Each is a screen size and a triangle ratio, such as 0.25:0.45,0.08:0.15. The screen size is a fraction of the view height",
        HelpName = "levels",
        CustomParser = static result => ParseList(result, static text =>
            text.Split(':') is [var size, var ratio] && Ratio(size) is { } screenSize && Ratio(ratio) is { } triangles
                ? new LodTarget(screenSize, triangles)
                : (LodTarget?)null)
    };

    public static T[] ParseList<T>(ArgumentResult result, Func<string, T?> parse) where T : struct
    {
        var values = new List<T>();
        foreach (var part in result.Tokens.SelectMany(static token => token.Value.Split(',')))
        {
            if (parse(part) is { } value)
                values.Add(value);
            else
                result.AddError($"'{part}' is not a valid level of detail.");
        }
        return [.. values];
    }

    public static float? Ratio(string text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is > 0f and < 1f ? value : null;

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
