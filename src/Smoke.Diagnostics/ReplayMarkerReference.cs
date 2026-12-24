namespace Smoke.Diagnostics;

/// <summary>Identifies a marker inside a recorded session.</summary>
public readonly record struct ReplayMarkerReference(string Path, int Marker)
{
    public static ReplayMarkerReference Parse(string reference)
    {
        const string suffix = "#bug-";
        var separator = reference.LastIndexOf(suffix, StringComparison.Ordinal);
        if (separator <= 0 || !int.TryParse(reference.AsSpan(separator + suffix.Length), out var marker) || marker <= 0)
            throw new InvalidDataException("Expected a reproduction reference in the form PATH#bug-N.");

        return new(System.IO.Path.GetFullPath(reference[..separator]), marker);
    }
}
