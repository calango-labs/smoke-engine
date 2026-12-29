namespace Smoke.Inspection;

/// <summary>Safe artifact path helpers matching the interoperability v1 directory layout.</summary>
public static class InspectionArtifactPaths
{
    public const string PartDirectoryName = "inspection";
    public const string ReportFileName = "inspection.json";

    private const int MaxSegmentLength = 128;

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Returns true when <paramref name="segment"/> is a single portable, safe path segment.</summary>
    public static bool IsSafePathSegment(string? segment)
    {
        if (string.IsNullOrEmpty(segment) || segment.Length > MaxSegmentLength)
            return false;

        if (segment is "." or "..")
            return false;

        if (!IsAsciiLetterOrDigit(segment[0]))
            return false;

        if (segment[^1] is '.' or ' ')
            return false;

        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (!IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
                return false;
        }

        var dotIndex = segment.IndexOf('.');
        var stem = dotIndex >= 0 ? segment[..dotIndex] : segment;
        return !ReservedWindowsNames.Contains(stem);
    }

    /// <summary>Builds <c>&lt;run&gt;/&lt;scenario&gt;/&lt;checkpoint&gt;/inspection/inspection.json</c>.</summary>
    public static string GetReportPath(string runDirectory, string scenario, string checkpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runDirectory);
        ValidateSegment(scenario, nameof(scenario));
        ValidateSegment(checkpoint, nameof(checkpoint));

        return Path.Combine(runDirectory, scenario, checkpoint, PartDirectoryName, ReportFileName);
    }

    private static void ValidateSegment(string segment, string paramName)
    {
        if (!IsSafePathSegment(segment))
        {
            throw new ArgumentException(
                $"Path segment '{segment}' is invalid. Use 1-{MaxSegmentLength} ASCII letters, digits, '.', '_' or '-', starting with a letter or digit and avoiding reserved names.",
                paramName);
        }
    }

    private static bool IsAsciiLetterOrDigit(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
}
