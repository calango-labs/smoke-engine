using Smoke.Assets.World;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Cli.World;

/// <summary>A route that a game authors for <c>smoke world simulate</c>. The character walks the legs in order.</summary>
public sealed record SimulationRoute(SimulationRouteLeg[] Legs)
{
    /// <exception cref="InvalidDataException">The file is not a route.</exception>
    public static SimulationRoute Load(string path)
    {
        try
        {
            var route = JsonSerializer.Deserialize(File.ReadAllBytes(path), SimulationRouteJsonContext.Default.SimulationRoute);
            return route is { Legs.Length: > 0 } && Array.TrueForAll(route.Legs, static leg => leg is not null)
                ? route
                : throw new InvalidDataException($"The route '{path}' has no legs.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The route '{path}' is invalid: {ex.Message}", ex);
        }
    }

    /// <summary>The walk through the world that <c>smoke world generate</c> makes.</summary>
    internal static SimulationRoute Reference { get; } = new(
    [
        Leg("A_courtyard_out", "courtyard", "courtyard.spawn", "portal.courtyard_to_rampway"),
        Leg("B_rampway_up", "rampway", "portal.rampway_from_courtyard", "portal.rampway_to_gallery"),
        Leg("C_gallery_exit", "gallery", "portal.gallery_from_rampway", "gallery.exit"),
        Leg("B_rampway_back", "rampway", "portal.rampway_to_gallery", "portal.rampway_from_courtyard"),
        Leg("A_courtyard_back", "courtyard", "portal.courtyard_to_rampway", "courtyard.spawn")
    ]);

    private static SimulationRouteLeg Leg(string name, string region, string from, string to) => new(new(to), new(from), region, name);
}

/// <param name="To">Where the leg ends.</param>
/// <param name="From">Where the leg starts. Without it, where the leg before it was meant to end.</param>
/// <param name="Region">The region that holds both points. It can be omitted in a world with one region.</param>
/// <param name="Name">The name in the report. Without it, the number of the leg.</param>
public sealed record SimulationRouteLeg(SimulationRoutePoint To, SimulationRoutePoint? From = null, string? Region = null, string? Name = null);

/// <summary>A point of a route, written in JSON as the semantic ID of an object or as <c>[x, y, z]</c>.</summary>
[JsonConverter(typeof(SimulationRoutePointConverter))]
public sealed record SimulationRoutePoint(string? SemanticId, Vector3 Position = default)
{
    internal Vector3? Resolve(CookedWorldRegion region) => SemanticId is null ? Position : region.FindBySemanticId(SemanticId)?.WorldPosition;

    public override string ToString() => SemanticId ?? FormattableString.Invariant($"({Position.X:F2}, {Position.Y:F2}, {Position.Z:F2})");
}

internal sealed class SimulationRoutePointConverter : JsonConverter<SimulationRoutePoint>
{
    public override SimulationRoutePoint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 } id)
            return new(id);
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("A point is a semantic ID or [x, y, z].");
        Span<float> values = stackalloc float[3];
        foreach (ref var value in values)
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetSingle(out value) || !float.IsFinite(value))
                throw new JsonException("A position has three numbers.");
        }
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
            throw new JsonException("A position has three numbers.");
        return new(null, new(values));
    }

    public override void Write(Utf8JsonWriter writer, SimulationRoutePoint value, JsonSerializerOptions options) => throw new NotSupportedException();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(SimulationRoute))]
internal sealed partial class SimulationRouteJsonContext : JsonSerializerContext;
