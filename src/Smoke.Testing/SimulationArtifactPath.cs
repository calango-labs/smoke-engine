namespace Smoke.Testing;

/// <summary>Validates safe single-segment artifact identifiers and resolves deterministic report paths.</summary>
public static class SimulationArtifactPath
{
    public const int MaxSegmentLength = 128;
    public const string SimulationPartName = "simulation";
    public const string SimulationReportFileName = "simulation.json";

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Validates that <paramref name="segment"/> is a single portable path segment without traversal or reserved characters.</summary>
    public static void ValidateSegment(string segment, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segment, paramName);

        if (segment.Length > MaxSegmentLength)
            throw new ArgumentException($"Path segment '{segment}' exceeds maximum length of {MaxSegmentLength} characters.", paramName);

        if (segment is "." or ".." || segment[0] == '.' || segment[^1] == '.' || segment[0] == ' ' || segment[^1] == ' ')
            throw new ArgumentException($"Path segment '{segment}' must not start or end with a dot or whitespace.", paramName);

        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            var valid = (c is >= 'a' and <= 'z') ||
                        (c is >= 'A' and <= 'Z') ||
                        (c is >= '0' and <= '9') ||
                        c is '-' or '_' or '.';
            if (!valid)
                throw new ArgumentException($"Path segment '{segment}' contains unsupported character '{c}'.", paramName);
        }

        var dotIndex = segment.IndexOf('.');
        var stem = dotIndex >= 0 ? segment[..dotIndex] : segment;
        if (ReservedWindowsNames.Contains(stem))
            throw new ArgumentException($"Path segment '{segment}' uses a reserved device name.", paramName);
    }

    /// <summary>
    /// Resolves <c>&lt;runDirectory&gt;/&lt;scenario&gt;/&lt;checkpoint&gt;/&lt;part&gt;/&lt;fileName&gt;</c>
    /// after validating each relative path segment.
    /// </summary>
    public static string Resolve(
        string runDirectory,
        string scenario,
        string checkpoint,
        string part = SimulationPartName,
        string fileName = SimulationReportFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runDirectory);
        ValidateSegment(scenario, nameof(scenario));
        ValidateSegment(checkpoint, nameof(checkpoint));
        ValidateSegment(part, nameof(part));
        ValidateSegment(fileName, nameof(fileName));

        var fullRunRoot = Path.GetFullPath(runDirectory);
        return Path.Combine(fullRunRoot, scenario, checkpoint, part, fileName);
    }
}
