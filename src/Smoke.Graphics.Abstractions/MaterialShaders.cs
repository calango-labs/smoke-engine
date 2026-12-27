using System.Buffers.Binary;

namespace Smoke.Graphics.Abstractions;

/// <summary>Typed handle identifying a registered custom material shader owned by an <see cref="IViewportRenderer"/>.</summary>
public readonly record struct MaterialShaderHandle(int Value)
{
    public static MaterialShaderHandle Invalid => default;
    public bool IsValid => Value > 0;
}

/// <summary>
/// Pre-compiled SPIR-V bytecode and pipeline flags for a custom material shader sharing the engine's scene layout.
/// </summary>
public readonly record struct MaterialShaderDescription
{
    public const uint SpirvMagic = 0x07230203u;
    public const int MinSpirvByteLength = 20;

    public string Name { get; init; } = "CustomMaterial";

    /// <summary>Required SPIR-V fragment shader module targeting the engine's surface contract.</summary>
    public ReadOnlyMemory<byte> FragmentSpirv { get; init; }

    /// <summary>Optional SPIR-V vertex shader module. Leave empty to reuse the engine's static, instanced, and skinned vertex shaders.</summary>
    public ReadOnlyMemory<byte> VertexSpirv { get; init; }

    /// <summary>When true, the renderer captures opaque color and depth before the translucent pass for refraction or absorption.</summary>
    public bool ReadsOpaqueScene { get; init; }

    /// <summary>
    /// When true, materials using this shader skip the default depth pre-pass and write depth in the color pass so
    /// vertex-displaced geometry does not Z-fight against an undisplaced pre-pass.
    /// </summary>
    public bool ModifiesVertexPosition { get; init; }

    public MaterialShaderDescription() { }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new ArgumentException("Shader name must not be empty.", nameof(Name));
        ValidateSpirv(FragmentSpirv.Span, nameof(FragmentSpirv));
        if (!VertexSpirv.IsEmpty)
            ValidateSpirv(VertexSpirv.Span, nameof(VertexSpirv));
    }

    private static void ValidateSpirv(ReadOnlySpan<byte> spirv, string paramName)
    {
        if (spirv.Length < MinSpirvByteLength)
            throw new ArgumentException($"{paramName} must contain at least {MinSpirvByteLength} bytes of SPIR-V bytecode.", paramName);
        if ((spirv.Length & 3) != 0)
            throw new ArgumentException($"{paramName} length ({spirv.Length}) must be a multiple of 4 bytes.", paramName);
        if (BinaryPrimitives.ReadUInt32LittleEndian(spirv) != SpirvMagic)
            throw new ArgumentException($"{paramName} does not start with the SPIR-V magic header.", paramName);
    }
}

/// <summary>Registers game-supplied material shaders for use via <see cref="MeshMaterial.CustomShader"/>.</summary>
public interface IMaterialShaderRegistry
{
    MaterialShaderHandle RegisterMaterialShader(in MaterialShaderDescription description) => MaterialShaderHandle.Invalid;
    /// <summary>
    /// Registers the renderer's own lake surface, tuned by <see cref="LakeWater"/>. Release it with
    /// <see cref="UnregisterMaterialShader"/>. Invalid when the renderer was built without it.
    /// </summary>
    MaterialShaderHandle RegisterLakeWaterShader() => MaterialShaderHandle.Invalid;
    bool UnregisterMaterialShader(MaterialShaderHandle handle) => false;
}
