using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>glTF alpha modes. <see cref="Blend"/> draws after opaque geometry without writing depth or casting shadows.</summary>
public enum MaterialAlphaMode : byte { Opaque = 0, Mask = 1, Blend = 2 }

/// <summary>Shader evaluation preset selecting surface response in the PBR viewport fragment shader.</summary>
public enum MaterialShaderPreset : byte
{
    StandardPbr = 0,
    FoliageWind = 1,
    TerrainSplat = 2,
    /// <summary>Water surface with animated normals and optical depth in metres in the first UV component.</summary>
    Water = 3,
    UnlitEmissive = 4,
    /// <summary>Precipitation billboards scatter local light independently of their camera-facing surface normal.</summary>
    RainScattering = 5
}

/// <summary>A packed position, linear RGB vertex color, object-space normal, texture coordinate and tangent.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct MeshVertex
{
    public readonly float X;
    public readonly float Y;
    public readonly float Z;
    public readonly float R;
    public readonly float G;
    public readonly float B;
    public readonly float NX;
    public readonly float NY;
    public readonly float NZ;
    public readonly float U;
    public readonly float V;
    public readonly float TX;
    public readonly float TY;
    public readonly float TZ;
    public readonly float TW;
    public MeshVertex(float x, float y, float z, float r, float g, float b,
        float nx = 0f, float ny = 1f, float nz = 0f, float u = 0f, float v = 0f,
        float tx = 0f, float ty = 0f, float tz = 0f, float tw = 1f)
    {
        X = x; Y = y; Z = z;
        R = r; G = g; B = b;
        NX = nx; NY = ny; NZ = nz;
        U = u; V = v;
        TX = tx; TY = ty; TZ = tz; TW = tw;
    }
}

/// <summary>World-space XZ rectangle (origin and size in metres) covered by a terrain splat control map.</summary>
public readonly record struct SplatControlRect(float OriginX, float OriginZ, float SizeX, float SizeZ);

/// <summary>
/// Gradient map for foliage cards (<see cref="MeshMaterial.FoliageColors"/>): the card's brightness picks a colour between a shade
/// and a light, and world-space noise picks between two such pairs, so a field shifts between, say, straw gold and olive green
/// without any change to the texture. Colours are linear RGB.
/// </summary>
public readonly record struct FoliagePalette(Vector3 ShadeA, Vector3 LightA, Vector3 ShadeB, Vector3 LightB)
{
    /// <summary>
    /// Takes the shade-to-light position from the vertex colour (dark root, light tip) instead of the card's texture brightness, so
    /// geometry without any texture, such as procedural grass blades, can use the palette.
    /// </summary>
    public bool VertexShading { get; init; }
}

/// <summary>Material factors shared by all indices in a mesh primitive.</summary>
public readonly record struct MeshMaterial(string Name, float Red, float Green, float Blue, float Alpha, float Metallic, float Roughness)
{
    public static MeshMaterial PreviewDefault { get; } = new("Preview Default", 1f, 1f, 1f, 1f, 0f, 0.8f);
    public int? BaseColorTextureIndex { get; init; }
    public int? NormalTextureIndex { get; init; }
    public float NormalScale { get; init; } = 1f;
    public int? MetallicRoughnessTextureIndex { get; init; }
    public int? OcclusionTextureIndex { get; init; }
    public float OcclusionStrength { get; init; } = 1f;
    public int? EmissiveTextureIndex { get; init; }

    /// <summary>Optional linear RGB self-illumination added independently of lighting and shadows.</summary>
    public float EmissiveRed { get; init; }
    public float EmissiveGreen { get; init; }
    public float EmissiveBlue { get; init; }

    public MaterialAlphaMode AlphaMode { get; init; } = MaterialAlphaMode.Opaque;
    public MaterialShaderPreset ShaderPreset { get; init; } = MaterialShaderPreset.StandardPbr;
    public float AlphaCutoff { get; init; } = 0.5f;
    public bool DoubleSided { get; init; }

    /// <summary>
    /// Hides texture repetition on large terrain: blends a second rotated, rescaled sample over UVs that repeat past
    /// 0..1 and modulates rough surfaces with low-frequency world-space color waves. Leave it off for texture atlases,
    /// trim sheets, walls and paving, where the second sample lands on unrelated texels and the waves read as stripes.
    /// </summary>
    public bool BreaksUpTiling { get; init; }

    /// <summary>
    /// Terrain splat: ground layers tiled in world metres (the UVs are world XZ), weighted per pixel by a control map covering
    /// <see cref="ControlRect"/>. Layers blend by height, and steep slopes turn to rock (layer 2) on their own. Needs the three
    /// splat textures and a tile size per layer (<see cref="SplatLayerMetersA"/>, <see cref="SplatLayerMetersB"/>).
    /// </summary>
    public bool TerrainSplat { get; init; }

    /// <summary>
    /// The terrain splat's 2D-array images (one layer per ground layer): the albedo array holds colour in RGB and the layer
    /// height in alpha; the normal array is packed for BC3 as roughness in R, the tangent-space normal's Y in G and its X in A
    /// (the shader rebuilds Z). All three splat indices are set together.
    /// </summary>
    public int? SplatAlbedoTextureIndex { get; init; }
    public int? SplatNormalTextureIndex { get; init; }

    /// <summary>
    /// RGBA8 control map: R is the base layer index, G the overlay layer index and B the overlay weight (0–255). It is read
    /// texel by texel and blended in the shader, so the layer indices are never filtered. A is how far the ground stands above
    /// nearby water, which soaks it: 0 at the waterline, 255 from <see cref="SplatShoreHeightMeters"/> up or where no water is near.
    /// </summary>
    public int? SplatControlTextureIndex { get; init; }

    /// <summary>Height above water that the alpha of the splat control map reaches at 255. The shader assumes 1 m.</summary>
    public const float SplatShoreHeightMeters = 1f;

    /// <summary>World-space XZ rectangle in metres that the control map covers.</summary>
    public SplatControlRect ControlRect { get; init; }

    /// <summary>
    /// Size in metres of one tile of splat layers 0-3 (x..w) and 4-7 (<see cref="SplatLayerMetersB"/>), for example the real
    /// scan size of a Megascans surface. Every layer the arrays hold needs a positive size.
    /// </summary>
    public Vector4 SplatLayerMetersA { get; init; }

    /// <summary>Tile size in metres of splat layers 4-7; see <see cref="SplatLayerMetersA"/>.</summary>
    public Vector4 SplatLayerMetersB { get; init; }

    /// <summary>
    /// A blended volume (mist, smoke shell): the opacity fades where the surface turns edge-on to the camera, so the
    /// silhouette dissolves instead of drawing a hard outline. Needs <see cref="MaterialAlphaMode.Blend"/>.
    /// </summary>
    public bool SoftVolume { get; init; }

    /// <summary>
    /// World-space depth fade distance in metres for soft particles (<see cref="MaterialAlphaMode.Blend"/>).
    /// Values greater than zero smoothly fade particle alpha near opaque scene geometry to avoid hard intersections.
    /// </summary>
    public float SoftParticleDistance { get; init; }

    /// <summary>
    /// Foliage cards (grass, leaves): both faces keep the authored vertex normal instead of flipping it on back faces,
    /// so double-sided cards with upward normals are lit like the ground they grow from.
    /// </summary>
    public bool FoliageCard { get; init; }

    /// <summary>
    /// Recolours a foliage card through a gradient map instead of using the texture's own colours (needs <see cref="FoliageCard"/>).
    /// The texture then only supplies the blade shading; null keeps its colours.
    /// </summary>
    public FoliagePalette? FoliageColors { get; init; }

    /// <summary>Terrain splat layer index [0..7] selected automatically on steep rock slopes (default 2).</summary>
    public int SplatRockLayer { get; init; } = 2;

    /// <summary>
    /// Rough share [0..1] of the terrain splat's grass layer (0) that opens onto the soil layer (1), in the same places where a
    /// grass field with the same <see cref="GrassFieldStyle.BareGround"/> grows no lawn (default 0).
    /// </summary>
    public float SplatBareGround { get; init; }

    /// <summary>Wrap/back-scatter subsurface scattering strength [0..1] for skin, foliage, and thin organics.</summary>
    public float SubsurfaceStrength { get; init; }

    /// <summary>Linear RGB subsurface scattering tint [0..1] applied when <see cref="SubsurfaceStrength"/> is positive.</summary>
    public Vector3 SubsurfaceColor { get; init; } = Vector3.One;

    /// <summary>Hemisphere wrap factor [0..1] softening the light terminator when <see cref="SubsurfaceStrength"/> is positive.</summary>
    public float SubsurfaceWrap { get; init; } = SubsurfaceProfile.DefaultWrap;

    /// <summary>Secondary dielectric clearcoat lobe intensity [0..1] for lacquered surfaces and painted vehicle bodies.</summary>
    public float ClearcoatStrength { get; init; }

    /// <summary>Roughness of the secondary clearcoat lobe [0.04..1] (default 0.1).</summary>
    public float ClearcoatRoughness { get; init; } = ClearcoatProfile.DefaultRoughness;

    /// <summary>Optical transmission factor [0..1] for glass, windows, and scopes. Zero keeps the material opaque.</summary>
    public float Transmission { get; init; }

    /// <summary>Dielectric index of refraction [1.0..2.5] (default 1.5, matching standard dielectric F0 = 0.04).</summary>
    public float Ior { get; init; } = TransmissionProfile.DefaultIor;

    /// <summary>Optical thickness in metres (&gt;= 0) for glass refraction offset and Beer-Lambert attenuation (0 = thin-walled).</summary>
    public float Thickness { get; init; }

    /// <summary>Linear RGB attenuation tint [0..1] applied to transmitted light when <see cref="Transmission"/> is positive.</summary>
    public Vector3 AttenuationColor { get; init; } = Vector3.One;

    /// <summary>Specular microfacet anisotropy [-1..1] aligned with vertex tangent/bitangent (0 = isotropic).</summary>
    public float AnisotropyStrength { get; init; }

    /// <summary>Bitmask of active extended PBR profile features on this material.</summary>
    public MaterialProfileFeatures ActiveProfileFeatures
    {
        get
        {
            var features = MaterialProfileFeatures.None;
            if (ClearcoatStrength > 0f) features |= MaterialProfileFeatures.Clearcoat;
            if (SubsurfaceStrength > 0f) features |= MaterialProfileFeatures.Subsurface;
            if (Transmission > 0f) features |= MaterialProfileFeatures.Transmission;
            if (AnisotropyStrength != 0f) features |= MaterialProfileFeatures.Anisotropy;
            return features;
        }
    }

    /// <summary>True when any extended PBR feature (clearcoat, subsurface, transmission, anisotropy) is active.</summary>
    public bool HasExtendedPbrProfile => ActiveProfileFeatures != MaterialProfileFeatures.None;

    /// <summary>True when optical transmission/refraction is enabled on this material.</summary>
    public bool IsTransmissive => Transmission > 0f;

    /// <summary>True when this material renders in the translucent pass (alpha-blended or optically transmissive).</summary>
    public bool UsesTranslucentPass => AlphaMode == MaterialAlphaMode.Blend || Transmission > 0f;

    /// <summary>Returns a copy of this material with the validated clearcoat profile applied.</summary>
    public MeshMaterial WithClearcoat(in ClearcoatProfile profile)
    {
        profile.Validate();
        return this with
        {
            ClearcoatStrength = profile.Strength,
            ClearcoatRoughness = profile.Roughness
        };
    }

    /// <summary>Returns a copy of this material with the validated subsurface scattering profile applied.</summary>
    public MeshMaterial WithSubsurface(in SubsurfaceProfile profile)
    {
        profile.Validate();
        return this with
        {
            SubsurfaceStrength = profile.Strength,
            SubsurfaceColor = profile.Color,
            SubsurfaceWrap = profile.Wrap
        };
    }

    /// <summary>Returns a copy of this material with the validated glass/transmission profile applied.</summary>
    public MeshMaterial WithTransmission(in TransmissionProfile profile)
    {
        profile.Validate();
        return this with
        {
            Transmission = profile.Factor,
            Ior = profile.Ior,
            Thickness = profile.Thickness,
            AttenuationColor = profile.AttenuationColor
        };
    }

    /// <summary>Optional custom material shader registered with <see cref="IMaterialShaderRegistry"/>.</summary>
    public MaterialShaderHandle CustomShader { get; init; }

    /// <summary>Custom per-material shader parameters exposed as <c>material.customParams[0..3]</c>.</summary>
    public Vector4 CustomParams0 { get; init; }
    /// <inheritdoc cref="CustomParams0"/>
    public Vector4 CustomParams1 { get; init; }
    /// <inheritdoc cref="CustomParams0"/>
    public Vector4 CustomParams2 { get; init; }
    /// <inheritdoc cref="CustomParams0"/>
    public Vector4 CustomParams3 { get; init; }
}

/// <summary>An indexed range rendered with one material.</summary>
public readonly record struct MeshPrimitive(uint FirstIndex, uint IndexCount, uint MaterialIndex, bool HasVertexNormals = true);

/// <summary>CPU-side triangle-list mesh data, ready for a graphics backend to upload.</summary>
public sealed class MeshData
{
    private readonly MeshVertex[] _vertices;
    private readonly uint[] _indices;
    private readonly MeshPrimitive[] _primitives;
    private readonly MeshMaterial[] _materials;

    public MeshData(string name, MeshVertex[] vertices, uint[] indices)
        : this(name, vertices, indices, [new MeshPrimitive(0, GetIndexCount(indices), 0)], [MeshMaterial.PreviewDefault], false)
    {
    }

    public MeshData(string name, MeshVertex[] vertices, uint[] indices, MeshPrimitive[] primitives, MeshMaterial[] materials)
        : this(name, vertices, indices, primitives, materials, false)
    {
    }

    /// <summary>Creates mesh data by taking ownership of the supplied arrays, avoiding a second copy for import pipelines.</summary>
    /// <remarks>Callers must not read or mutate the arrays after this call.</remarks>
    public static MeshData CreateFromOwnedArrays(
        string name,
        MeshVertex[] vertices,
        uint[] indices,
        MeshPrimitive[] primitives,
        MeshMaterial[] materials,
        MeshMemoryCategory memoryCategory = MeshMemoryCategory.Scene) =>
        new(name, vertices, indices, primitives, materials, true) { MemoryCategory = memoryCategory };

    private MeshData(string name, MeshVertex[] vertices, uint[] indices, MeshPrimitive[] primitives, MeshMaterial[] materials, bool takeOwnership)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(primitives);
        ArgumentNullException.ThrowIfNull(materials);
        if (vertices.Length == 0)
            throw new ArgumentException("A mesh must contain vertices.", nameof(vertices));
        if (indices.Length == 0 || indices.Length % 3 != 0)
            throw new ArgumentException("A triangle-list mesh must contain a non-zero index count divisible by three.", nameof(indices));
        if (materials.Length == 0)
            throw new ArgumentException("A mesh must have at least one material.", nameof(materials));
        if (primitives.Length == 0)
            throw new ArgumentException("A mesh must have at least one primitive.", nameof(primitives));
        for (var index = 0; index < vertices.Length; index++)
        {
            var vertex = vertices[index];
            if (!float.IsFinite(vertex.X) || !float.IsFinite(vertex.Y) || !float.IsFinite(vertex.Z) ||
                !float.IsFinite(vertex.R) || !float.IsFinite(vertex.G) || !float.IsFinite(vertex.B) ||
                !float.IsFinite(vertex.NX) || !float.IsFinite(vertex.NY) || !float.IsFinite(vertex.NZ) ||
                !float.IsFinite(vertex.U) || !float.IsFinite(vertex.V) ||
                !float.IsFinite(vertex.TX) || !float.IsFinite(vertex.TY) || !float.IsFinite(vertex.TZ) || !float.IsFinite(vertex.TW) ||
                vertex.NX * vertex.NX + vertex.NY * vertex.NY + vertex.NZ * vertex.NZ < 1e-12f)
                throw new ArgumentException($"Vertex {index} contains a non-finite component.", nameof(vertices));
        }
        for (var index = 0; index < indices.Length; index++)
        {
            if (indices[index] >= vertices.Length)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Index {index} references vertex {indices[index]}, but there are only {vertices.Length} vertices.");
        }
        for (var index = 0; index < materials.Length; index++)
        {
            var material = materials[index];
            if (string.IsNullOrWhiteSpace(material.Name) ||
                material.BaseColorTextureIndex is < 0 || material.NormalTextureIndex is < 0 ||
                material.MetallicRoughnessTextureIndex is < 0 || material.OcclusionTextureIndex is < 0 ||
                material.EmissiveTextureIndex is < 0 ||
                !float.IsFinite(material.Red) || !float.IsFinite(material.Green) || !float.IsFinite(material.Blue) || !float.IsFinite(material.Alpha) ||
                !float.IsFinite(material.Metallic) || !float.IsFinite(material.Roughness) ||
                !float.IsFinite(material.NormalScale) || !float.IsFinite(material.OcclusionStrength) || !float.IsFinite(material.AlphaCutoff) ||
                !float.IsFinite(material.EmissiveRed) || !float.IsFinite(material.EmissiveGreen) || !float.IsFinite(material.EmissiveBlue) ||
                material.Red is < 0 or > 1 || material.Green is < 0 or > 1 || material.Blue is < 0 or > 1 || material.Alpha is < 0 or > 1 ||
                material.Metallic is < 0 or > 1 || material.Roughness is < 0 or > 1 ||
                material.NormalScale < 0 || material.OcclusionStrength is < 0 or > 1 || material.AlphaCutoff < 0 ||
                !Enum.IsDefined(material.AlphaMode) ||
                material.EmissiveRed < 0 || material.EmissiveGreen < 0 || material.EmissiveBlue < 0 ||
                !float.IsFinite(material.SubsurfaceStrength) || material.SubsurfaceStrength is < 0 or > 1 ||
                !float.IsFinite(material.SubsurfaceWrap) || material.SubsurfaceWrap is < 0 or > 1 ||
                !IsUnitColor(material.SubsurfaceColor) ||
                !float.IsFinite(material.ClearcoatStrength) || material.ClearcoatStrength is < 0 or > 1 ||
                !float.IsFinite(material.ClearcoatRoughness) || material.ClearcoatRoughness is < 0 or > 1 ||
                !float.IsFinite(material.AnisotropyStrength) || material.AnisotropyStrength is < -1 or > 1 ||
                !float.IsFinite(material.Transmission) || material.Transmission is < 0 or > 1 ||
                !float.IsFinite(material.Ior) || material.Ior is < TransmissionProfile.MinimumIor or > TransmissionProfile.MaximumIor ||
                !float.IsFinite(material.Thickness) || material.Thickness < 0 ||
                !IsUnitColor(material.AttenuationColor) ||
                !IsFinite(material.CustomParams0) || !IsFinite(material.CustomParams1) ||
                !IsFinite(material.CustomParams2) || !IsFinite(material.CustomParams3))
                throw new ArgumentException($"Material {index} contains invalid factors.", nameof(materials));
        }
        for (var index = 0; index < primitives.Length; index++)
        {
            var primitive = primitives[index];
            if (primitive.IndexCount == 0 || primitive.IndexCount % 3 != 0 ||
                (ulong)primitive.FirstIndex + primitive.IndexCount > (ulong)indices.Length || primitive.MaterialIndex >= materials.Length)
                throw new ArgumentException($"Primitive {index} has an invalid index range or material reference.", nameof(primitives));
        }

        Name = name;
        _vertices = takeOwnership ? vertices : (MeshVertex[])vertices.Clone();
        _indices = takeOwnership ? indices : (uint[])indices.Clone();
        _primitives = takeOwnership ? primitives : (MeshPrimitive[])primitives.Clone();
        _materials = takeOwnership ? materials : (MeshMaterial[])materials.Clone();
    }

    public string Name { get; }
    public MeshMemoryCategory MemoryCategory { get; init; } = MeshMemoryCategory.Scene;
    public MorphTargetSet? MorphTargets { get; private init; }
    public ReadOnlyMemory<MeshVertex> Vertices => _vertices;
    public ReadOnlyMemory<uint> Indices => _indices;
    public ReadOnlyMemory<MeshPrimitive> Primitives => _primitives;
    public ReadOnlyMemory<MeshMaterial> Materials => _materials;

    /// <summary>Returns a mesh sharing the same geometry and material arrays with the given optional morph targets attached.</summary>
    public MeshData WithMorphTargets(MorphTargetSet? morphTargets)
    {
        if (morphTargets is not null && morphTargets.VertexCount != _vertices.Length)
            throw new ArgumentException($"Morph target set vertex count ({morphTargets.VertexCount}) must match mesh vertex count ({_vertices.Length}).", nameof(morphTargets));
        if (ReferenceEquals(MorphTargets, morphTargets))
            return this;
        return new MeshData(Name, _vertices, _indices, _primitives, _materials, MemoryCategory, morphTargets);
    }

    private MeshData(string name, MeshVertex[] vertices, uint[] indices, MeshPrimitive[] primitives, MeshMaterial[] materials,
        MeshMemoryCategory memoryCategory, MorphTargetSet? morphTargets)
    {
        Name = name;
        _vertices = vertices;
        _indices = indices;
        _primitives = primitives;
        _materials = materials;
        MemoryCategory = memoryCategory;
        MorphTargets = morphTargets;
    }

    private static bool IsFinite(Vector4 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    private static bool IsUnitColor(Vector3 value) =>
        value.X is >= 0f and <= 1f && value.Y is >= 0f and <= 1f && value.Z is >= 0f and <= 1f;

    private static uint GetIndexCount(uint[] indices)
    {
        ArgumentNullException.ThrowIfNull(indices);
        return checked((uint)indices.Length);
    }
}
