using System.Text.Json.Serialization;

namespace Smoke.ShaderVariants;

public sealed class ShaderVariantManifest
{
    [JsonPropertyName("compiler")]
    public string Compiler { get; set; } = "auto";

    [JsonPropertyName("shaders")]
    public List<ShaderVariantEntry> Shaders { get; set; } = [];
}

public sealed class ShaderVariantEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "fragment";

    [JsonPropertyName("entryPoint")]
    public string EntryPoint { get; set; } = "main";

    [JsonPropertyName("features")]
    public List<ShaderVariantFeatureSpec> Features { get; set; } = [];

    [JsonPropertyName("maxVariants")]
    public int MaxVariants { get; set; } = 256;
}

public sealed class ShaderVariantFeatureSpec
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("define")]
    public string? Define { get; set; }

    [JsonPropertyName("requires")]
    public List<string>? Requires { get; set; }

    [JsonPropertyName("conflicts")]
    public List<string>? Conflicts { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ShaderVariantManifest))]
internal sealed partial class ShaderVariantJsonContext : JsonSerializerContext;
