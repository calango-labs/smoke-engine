using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets.Staging;

/// <summary>Trim-safe and Native AOT compatible converter for System.Numerics.Vector3.</summary>
public sealed class Vector3JsonConverter : JsonConverter<Vector3>
{
    public override Vector3 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            reader.Read();
            var x = reader.GetSingle();
            reader.Read();
            var y = reader.GetSingle();
            reader.Read();
            var z = reader.GetSingle();
            reader.Read();
            if (reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("Expected EndArray for Vector3.");
            return new Vector3(x, y, z);
        }

        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"Expected StartObject or StartArray for Vector3, got {reader.TokenType}.");

        float vx = 0f, vy = 0f, vz = 0f;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return new Vector3(vx, vy, vz);

            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                var val = reader.GetSingle();
                if (string.Equals(name, "x", StringComparison.OrdinalIgnoreCase)) vx = val;
                else if (string.Equals(name, "y", StringComparison.OrdinalIgnoreCase)) vy = val;
                else if (string.Equals(name, "z", StringComparison.OrdinalIgnoreCase)) vz = val;
            }
        }

        throw new JsonException("Unexpected end of JSON while reading Vector3.");
    }

    public override void Write(Utf8JsonWriter writer, Vector3 value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("x", value.X);
        writer.WriteNumber("y", value.Y);
        writer.WriteNumber("z", value.Z);
        writer.WriteEndObject();
    }
}
