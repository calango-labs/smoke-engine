using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Marks a scene behavior factory for compile-time discovery.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class SceneBehaviorAttribute : Attribute
{
    public SceneBehaviorAttribute(string id)
    {
        Id = id;
    }

    public string Id { get; }

    /// <summary>Model file stems (e.g. "prop_cisterna_base") that automatically bind to this behavior.</summary>
    public string[] DefaultModels { get; init; } = [];

    /// <summary>Entity name prefixes (e.g. "cisterna_base") that automatically bind to this behavior.</summary>
    public string[] DefaultNamePrefixes { get; init; } = [];
}

/// <summary>World-space pose of a behavior-owned dynamic visual.</summary>
public readonly record struct SceneBehaviorVisualPose(
    Vector3 Position,
    Quaternion Orientation,
    Vector3 Scale,
    Vector3 Tint,
    bool Visible);

/// <summary>Mappings from authored names to a generated behavior kind.</summary>
public interface ISceneBehaviorBinding<TKind> where TKind : struct, Enum
{
    TKind Kind { get; }
    string Id { get; }
    string[] DefaultModels { get; }
    string[] DefaultNamePrefixes { get; }
}

public static class SceneBehaviorBinding
{
    public static TKind Resolve<TKind, TBinding>(ReadOnlySpan<TBinding> bindings, string? explicitId, string? modelPath, string? entityName)
        where TKind : struct, Enum
        where TBinding : struct, ISceneBehaviorBinding<TKind>
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (!string.IsNullOrWhiteSpace(explicitId))
        {
            var id = explicitId.AsSpan().Trim();
            foreach (ref readonly var binding in bindings)
                if (id.Equals(binding.Id, comparison))
                    return binding.Kind;
            return default;
        }

        if (!string.IsNullOrWhiteSpace(modelPath))
        {
            var stem = Path.GetFileNameWithoutExtension(modelPath.AsSpan());
            foreach (ref readonly var binding in bindings)
                foreach (var model in binding.DefaultModels)
                    if (stem.Equals(model, comparison))
                        return binding.Kind;
        }

        if (!string.IsNullOrWhiteSpace(entityName))
            foreach (ref readonly var binding in bindings)
                foreach (var prefix in binding.DefaultNamePrefixes)
                    if (entityName.StartsWith(prefix, comparison))
                        return binding.Kind;

        return default;
    }
}
