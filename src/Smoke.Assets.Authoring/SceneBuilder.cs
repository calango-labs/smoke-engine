using System.Numerics;

namespace Smoke.Assets;

/// <summary>
/// Fluent builder for constructing authored <see cref="SceneDocument"/> hierarchies in pure, strongly-typed C#
/// with native <see cref="Vector3"/> coordinates, named hierarchy linking, and zero boilerplate.
/// </summary>
public sealed class SceneBuilder
{
    private readonly List<ScenePlacement> _entities = [];
    private readonly Dictionary<string, int> _namedIndices = new(StringComparer.Ordinal);

    public static SceneBuilder Create() => new();

    public int EntityCount => _entities.Count;

    public SceneBuilder AddEntity(string name, Action<EntityConfigurator>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_namedIndices.ContainsKey(name))
            throw new ArgumentException($"An entity with name '{name}' already exists in this scene builder.", nameof(name));

        var index = _entities.Count;
        var config = new EntityConfigurator(name, index, _namedIndices);
        configure?.Invoke(config);
        _entities.Add(config.Build());
        _namedIndices.Add(name, index);
        return this;
    }

    public SceneDocument Build(int version = SceneDocument.CurrentVersion) =>
        new(version, [.. _entities]);

    public Task SaveAsync(string path, int version = SceneDocument.CurrentVersion, CancellationToken cancellationToken = default) =>
        Build(version).SaveAsync(path, cancellationToken);

    public sealed class EntityConfigurator
    {
        private readonly string _name;
        private readonly int _index;
        private readonly IReadOnlyDictionary<string, int> _knownEntities;
        private int? _parentIndex;
        private string? _model;
        private Vector3 _position = Vector3.Zero;
        private Vector3 _rotationDegrees = Vector3.Zero;
        private Vector3 _scale = Vector3.One;
        private (Vector3 Center, Vector3 Size)? _collider;

        internal EntityConfigurator(string name, int index, IReadOnlyDictionary<string, int> knownEntities)
        {
            _name = name;
            _index = index;
            _knownEntities = knownEntities;
        }

        public EntityConfigurator ChildOf(int parentIndex)
        {
            if (parentIndex < 0 || parentIndex >= _index)
                throw new ArgumentOutOfRangeException(nameof(parentIndex), $"Parent index {parentIndex} must refer to an earlier registered entity (0..{_index - 1}).");
            _parentIndex = parentIndex;
            return this;
        }

        public EntityConfigurator ChildOf(string parentName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(parentName);
            if (!_knownEntities.TryGetValue(parentName, out var parentIndex))
                throw new ArgumentException($"Parent entity '{parentName}' was not found. Parent entities must be added to SceneBuilder before their children.", nameof(parentName));
            _parentIndex = parentIndex;
            return this;
        }

        public EntityConfigurator WithModel(string model)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            _model = model;
            return this;
        }

        public EntityConfigurator At(Vector3 position)
        {
            ValidateFinite(position, nameof(position));
            _position = position;
            return this;
        }

        public EntityConfigurator At(float x, float y, float z) => At(new Vector3(x, y, z));

        public EntityConfigurator Rotate(Vector3 degrees)
        {
            ValidateFinite(degrees, nameof(degrees));
            _rotationDegrees = degrees;
            return this;
        }

        public EntityConfigurator Rotate(float x, float y, float z) => Rotate(new Vector3(x, y, z));

        public EntityConfigurator WithScale(Vector3 scale)
        {
            ValidateFinite(scale, nameof(scale));
            if (scale.X <= 0 || scale.Y <= 0 || scale.Z <= 0)
                throw new ArgumentOutOfRangeException(nameof(scale), "Scale dimensions must be positive.");
            _scale = scale;
            return this;
        }

        public EntityConfigurator WithScale(float uniformScale) => WithScale(new Vector3(uniformScale));

        public EntityConfigurator WithScale(float x, float y, float z) => WithScale(new Vector3(x, y, z));

        public EntityConfigurator WithBoxCollider(Vector3 size, Vector3? center = null)
        {
            ValidateFinite(size, nameof(size));
            if (size.X <= 0 || size.Y <= 0 || size.Z <= 0)
                throw new ArgumentOutOfRangeException(nameof(size), "Collider size dimensions must be positive.");
            var actualCenter = center ?? Vector3.Zero;
            ValidateFinite(actualCenter, nameof(center));
            _collider = (actualCenter, size);
            return this;
        }

        public EntityConfigurator WithBoxCollider(float sizeX, float sizeY, float sizeZ, float centerX = 0, float centerY = 0, float centerZ = 0) =>
            WithBoxCollider(new Vector3(sizeX, sizeY, sizeZ), new Vector3(centerX, centerY, centerZ));

        internal ScenePlacement Build() => new(_name)
        {
            Parent = _parentIndex,
            Model = _model,
            Position = new SceneVector(_position.X, _position.Y, _position.Z),
            RotationDegrees = new SceneVector(_rotationDegrees.X, _rotationDegrees.Y, _rotationDegrees.Z),
            Scale = new SceneVector(_scale.X, _scale.Y, _scale.Z),
            Collider = _collider is { } c
                ? new SceneBox(new SceneVector(c.Center.X, c.Center.Y, c.Center.Z), new SceneVector(c.Size.X, c.Size.Y, c.Size.Z))
                : null
        };

        private static void ValidateFinite(Vector3 value, string paramName)
        {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
                throw new ArgumentException($"Vector '{paramName}' must have finite components.", paramName);
        }
    }
}
