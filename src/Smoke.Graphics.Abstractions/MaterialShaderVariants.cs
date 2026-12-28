using System.Text;

namespace Smoke.Graphics.Abstractions;

/// <summary>Describes one toggleable material shader feature bit with optional dependency and conflict masks.</summary>
public readonly record struct ShaderFeatureDefinition(
    string Name,
    int BitIndex,
    ulong RequiredMask = 0,
    ulong ConflictMask = 0);

/// <summary>
/// Immutable, Native AOT-compatible set of shader features (up to 64 bits) supporting transitive dependency
/// resolution, conflict checking, and canonical variant suffix formatting.
/// </summary>
public sealed class ShaderFeatureSet
{
    public const int MaximumFeatures = 64;

    private readonly ShaderFeatureDefinition[] _featuresByBit;
    private readonly Dictionary<string, ulong> _masksByName;
    private readonly ulong _definedMask;
    private readonly ulong[] _resolvedClosureByBit;

    public ShaderFeatureSet(ReadOnlySpan<ShaderFeatureDefinition> features)
    {
        if (features.Length > MaximumFeatures)
            throw new ArgumentOutOfRangeException(nameof(features), $"At most {MaximumFeatures} shader features are supported.");

        _featuresByBit = new ShaderFeatureDefinition[MaximumFeatures];
        _masksByName = new Dictionary<string, ulong>(features.Length, StringComparer.Ordinal);
        _resolvedClosureByBit = new ulong[MaximumFeatures];

        ulong defined = 0;
        for (var i = 0; i < features.Length; i++)
        {
            var feature = features[i];
            if (string.IsNullOrWhiteSpace(feature.Name))
                throw new ArgumentException($"Shader feature at index {i} must have a non-empty name.", nameof(features));
            if (feature.BitIndex is < 0 or >= MaximumFeatures)
                throw new ArgumentOutOfRangeException(nameof(features), $"Shader feature '{feature.Name}' bit index {feature.BitIndex} must be in [0, 63].");
            var bit = 1UL << feature.BitIndex;
            if ((defined & bit) != 0)
                throw new ArgumentException($"Duplicate shader feature bit index {feature.BitIndex} for '{feature.Name}'.", nameof(features));
            if (!_masksByName.TryAdd(feature.Name, bit))
                throw new ArgumentException($"Duplicate shader feature name '{feature.Name}'.", nameof(features));
            if ((feature.ConflictMask & bit) != 0)
                throw new ArgumentException($"Shader feature '{feature.Name}' cannot conflict with itself.", nameof(features));
            defined |= bit;
            _featuresByBit[feature.BitIndex] = feature;
        }

        _definedMask = defined;

        for (var bitIndex = 0; bitIndex < MaximumFeatures; bitIndex++)
        {
            var bit = 1UL << bitIndex;
            if ((defined & bit) == 0)
                continue;
            var feature = _featuresByBit[bitIndex];
            if ((feature.RequiredMask & ~defined) != 0)
                throw new ArgumentException($"Shader feature '{feature.Name}' requires an undefined feature bit.", nameof(features));
            if ((feature.ConflictMask & ~defined) != 0)
                throw new ArgumentException($"Shader feature '{feature.Name}' conflicts with an undefined feature bit.", nameof(features));
        }

        // Detect dependency cycles and precompute transitive closures for zero-allocation hot-path resolution.
        Span<byte> visitState = stackalloc byte[MaximumFeatures];
        for (var bitIndex = 0; bitIndex < MaximumFeatures; bitIndex++)
        {
            if ((defined & (1UL << bitIndex)) != 0)
                _resolvedClosureByBit[bitIndex] = ComputeClosure(bitIndex, visitState);
        }

        // Validate that no single feature's transitive closure contains a conflict.
        for (var bitIndex = 0; bitIndex < MaximumFeatures; bitIndex++)
        {
            if ((defined & (1UL << bitIndex)) == 0)
                continue;
            var closure = _resolvedClosureByBit[bitIndex];
            if (FindConflict(closure) is { } conflict)
                throw new InvalidOperationException($"Shader feature '{_featuresByBit[bitIndex].Name}' has conflicting transitive requirements ({conflict.Left} vs {conflict.Right}).");
        }
    }

    public ulong DefinedMask => _definedMask;
    public int Count => _masksByName.Count;

    public ulong GetMask(string featureName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(featureName);
        return _masksByName.TryGetValue(featureName, out var mask)
            ? mask
            : throw new KeyNotFoundException($"Unknown shader feature '{featureName}'.");
    }

    public bool TryGetMask(string featureName, out ulong mask)
    {
        if (string.IsNullOrWhiteSpace(featureName))
        {
            mask = 0;
            return false;
        }
        return _masksByName.TryGetValue(featureName, out mask);
    }

    /// <summary>Expands transitive feature dependencies and throws if any conflict or undefined bit is present.</summary>
    public ulong ResolveMask(ulong requestedMask)
    {
        if ((requestedMask & ~_definedMask) != 0)
            throw new ArgumentOutOfRangeException(nameof(requestedMask), "Requested shader feature mask contains undefined bits.");

        var resolved = ExpandDependencies(requestedMask);
        if (FindConflict(resolved) is { } conflict)
            throw new InvalidOperationException($"Shader feature conflict between '{conflict.Left}' and '{conflict.Right}'.");
        return resolved;
    }

    /// <summary>Zero-allocation attempt to expand transitive dependencies and validate against conflicts.</summary>
    public bool TryResolveMask(ulong requestedMask, out ulong resolvedMask)
    {
        if ((requestedMask & ~_definedMask) != 0)
        {
            resolvedMask = 0;
            return false;
        }

        var expanded = ExpandDependencies(requestedMask);
        if (FindConflict(expanded) is not null)
        {
            resolvedMask = 0;
            return false;
        }

        resolvedMask = expanded;
        return true;
    }

    /// <summary>Formats a canonical variant suffix ordered by bit index (empty string for mask 0).</summary>
    public string FormatVariantSuffix(ulong resolvedMask)
    {
        if (resolvedMask == 0)
            return string.Empty;
        if ((resolvedMask & ~_definedMask) != 0)
            throw new ArgumentOutOfRangeException(nameof(resolvedMask), "Shader feature mask contains undefined bits.");

        var sb = new StringBuilder();
        var remaining = resolvedMask;
        while (remaining != 0)
        {
            var bitIndex = System.Numerics.BitOperations.TrailingZeroCount(remaining);
            sb.Append('_');
            sb.Append(_featuresByBit[bitIndex].Name);
            remaining &= remaining - 1UL;
        }
        return sb.ToString();
    }

    private ulong ExpandDependencies(ulong requestedMask)
    {
        var resolved = requestedMask;
        var remaining = requestedMask;
        while (remaining != 0)
        {
            var bitIndex = System.Numerics.BitOperations.TrailingZeroCount(remaining);
            resolved |= _resolvedClosureByBit[bitIndex];
            remaining &= remaining - 1UL;
        }
        return resolved;
    }

    private ulong ComputeClosure(int bitIndex, Span<byte> visitState)
    {
        if (visitState[bitIndex] == 2)
            return _resolvedClosureByBit[bitIndex];
        if (visitState[bitIndex] == 1)
            throw new InvalidOperationException($"Cyclic shader feature dependency involving '{_featuresByBit[bitIndex].Name}'.");

        visitState[bitIndex] = 1;
        var closure = 1UL << bitIndex;
        var required = _featuresByBit[bitIndex].RequiredMask & ~(1UL << bitIndex);
        while (required != 0)
        {
            var depBit = System.Numerics.BitOperations.TrailingZeroCount(required);
            closure |= ComputeClosure(depBit, visitState);
            required &= required - 1UL;
        }
        visitState[bitIndex] = 2;
        _resolvedClosureByBit[bitIndex] = closure;
        return closure;
    }

    private (string Left, string Right)? FindConflict(ulong mask)
    {
        var remaining = mask;
        while (remaining != 0)
        {
            var bitIndex = System.Numerics.BitOperations.TrailingZeroCount(remaining);
            var conflicts = _featuresByBit[bitIndex].ConflictMask & mask;
            if (conflicts != 0)
            {
                var otherBit = System.Numerics.BitOperations.TrailingZeroCount(conflicts);
                return (_featuresByBit[bitIndex].Name, _featuresByBit[otherBit].Name);
            }
            remaining &= remaining - 1UL;
        }
        return null;
    }
}

/// <summary>
/// Maps resolved feature masks from a <see cref="ShaderFeatureSet"/> to registered <see cref="MaterialShaderHandle"/>s,
/// providing zero-allocation variant resolution with base-handle fallback.
/// </summary>
public sealed class MaterialShaderVariantSet
{
    private readonly Dictionary<ulong, MaterialShaderHandle> _variants = [];

    public MaterialShaderVariantSet(ShaderFeatureSet features, MaterialShaderHandle baseHandle)
    {
        ArgumentNullException.ThrowIfNull(features);
        if (!baseHandle.IsValid)
            throw new ArgumentException("Base shader handle must be valid.", nameof(baseHandle));

        Features = features;
        BaseHandle = baseHandle;
        _variants[0UL] = baseHandle;
    }

    public ShaderFeatureSet Features { get; }
    public MaterialShaderHandle BaseHandle { get; }
    public int RegisteredCount => _variants.Count;

    public void Register(ulong featureMask, MaterialShaderHandle handle)
    {
        if (!handle.IsValid)
            throw new ArgumentException("Variant shader handle must be valid.", nameof(handle));

        var resolved = Features.ResolveMask(featureMask);
        _variants[resolved] = handle;
    }

    /// <summary>Resolves the shader handle for <paramref name="requestedMask"/> without allocating.</summary>
    public MaterialShaderHandle Resolve(ulong requestedMask)
    {
        var resolved = Features.ResolveMask(requestedMask);
        return _variants.TryGetValue(resolved, out var handle) ? handle : BaseHandle;
    }

    /// <summary>Attempts to resolve an exact registered variant handle for <paramref name="requestedMask"/>.</summary>
    public bool TryResolve(ulong requestedMask, out MaterialShaderHandle handle)
    {
        if (!Features.TryResolveMask(requestedMask, out var resolved))
        {
            handle = MaterialShaderHandle.Invalid;
            return false;
        }
        return _variants.TryGetValue(resolved, out handle);
    }
}
