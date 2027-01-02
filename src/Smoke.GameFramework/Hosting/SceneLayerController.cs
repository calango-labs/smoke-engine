using System.Runtime.CompilerServices;

namespace Smoke.Hosting;

/// <summary>
/// A typed handle identifying one visual layer owned by a <see cref="SceneLayerController"/>.
/// </summary>
public readonly struct SceneLayer : IEquatable<SceneLayer>
{
    internal SceneLayerController? Owner { get; }
    internal int Index { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal SceneLayer(SceneLayerController owner, int index) => (Owner, Index) = (owner, index);

    /// <summary>Gets whether this handle refers to a layer created by a controller.</summary>
    public bool IsValid => Owner is not null;

    public bool Equals(SceneLayer other) => ReferenceEquals(Owner, other.Owner) && Index == other.Index;
    public override bool Equals(object? obj) => obj is SceneLayer other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Owner), Index);
    public static bool operator ==(SceneLayer left, SceneLayer right) => left.Equals(right);
    public static bool operator !=(SceneLayer left, SceneLayer right) => !left.Equals(right);
}

/// <summary>
/// Optional visual layer controller for a <see cref="GameScene"/>.
/// Groups resident root <see cref="Entity"/> handles into layers whose visibility can be toggled
/// or switched without duplicating meshes, batches, or scenes, and without adding state to
/// <see cref="GameScene"/> or <see cref="Entity"/> for games that do not opt in.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Residency vs. visibility:</strong> Hiding a layer toggles <see cref="Entity.Visible"/>
/// on its managed roots so attached parts follow automatically. All entities remain resident in
/// RAM and their mesh batches remain resident in VRAM; hiding a layer does not unload resources
/// or suspend gameplay simulation.
/// </para>
/// <para>
/// <strong>Ownership and visibility contract:</strong> Create the controller during scene loading,
/// define layers, assign each managed root to at most one layer, and call <see cref="Freeze"/>
/// before <see cref="GameScene.Initialize"/> so initial effective visibility is applied prior to
/// the first graphics submission. Entities not assigned to any layer remain independent, including those added later.
/// Entities removed from the scene leave their layer without effect.
/// </para>
/// <para>
/// After <see cref="Freeze"/>, the controller exclusively owns <see cref="Entity.Visible"/> for
/// managed roots. Use <see cref="SetLocalVisible"/> to change an entity's local visibility
/// (including while its layer is hidden); direct writes to <see cref="Entity.Visible"/> on
/// managed roots are not intercepted. Effective visibility is <c>localVisible &amp;&amp; layerActive</c>.
/// Do not manage the same root entity with multiple controllers simultaneously.
/// </para>
/// <para>
/// <strong>Threading and lifetime:</strong> Use exclusively on the scene's owning thread outside
/// concurrent <see cref="GameScene.Draw"/> calls. The controller holds no static references,
/// event subscriptions, or unmanaged resources; dropping references to the scene and controller
/// releases them normally.
/// </para>
/// </remarks>
public sealed class SceneLayerController
{
    private readonly GameScene _scene;
    private readonly int _layerCapacity;
    private readonly int _memberCapacity;
    private readonly bool[] _layerActive;
    private readonly Dictionary<Entity, int> _entityToSlot;

    // Staging storage used only during configuration before Freeze().
    private int[]? _layerCounts;
    private Entity[]? _stagedEntities;
    private int[]? _stagedLayerIndices;

    // Compact CSR storage built once in Freeze() for allocation-free O(|layer|) toggles.
    private int[]? _layerOffsets;
    private Entity[]? _memberEntities;
    private int[]? _memberLayerIndices;
    private bool[]? _memberLocalVisible;

    private int _layerCount;
    private int _memberCount;
    private bool _frozen;

    /// <summary>
    /// Creates a visual layer controller for <paramref name="scene"/> with explicit upfront capacities.
    /// </summary>
    /// <param name="scene">The scene whose root entities this controller will manage.</param>
    /// <param name="layerCapacity">Maximum number of layers that can be created.</param>
    /// <param name="memberCapacity">Maximum total number of root entities that can be assigned across all layers.</param>
    public SceneLayerController(GameScene scene, int layerCapacity, int memberCapacity)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentOutOfRangeException.ThrowIfNegative(layerCapacity);
        ArgumentOutOfRangeException.ThrowIfNegative(memberCapacity);

        _scene = scene;
        _layerCapacity = layerCapacity;
        _memberCapacity = memberCapacity;
        _layerActive = layerCapacity == 0 ? [] : new bool[layerCapacity];
        _layerCounts = layerCapacity == 0 ? [] : new int[layerCapacity];
        _stagedEntities = memberCapacity == 0 ? [] : new Entity[memberCapacity];
        _stagedLayerIndices = memberCapacity == 0 ? [] : new int[memberCapacity];
        _entityToSlot = new Dictionary<Entity, int>(memberCapacity);
    }

    /// <summary>
    /// Creates a visual layer controller for <paramref name="scene"/> with member capacity derived
    /// from the scene's current <see cref="GameScene.EntityCount"/>.
    /// </summary>
    public SceneLayerController(GameScene scene, int layerCapacity)
        : this(scene ?? throw new ArgumentNullException(nameof(scene)), layerCapacity, scene.EntityCount)
    {
    }

    /// <summary>Gets the scene managed by this controller.</summary>
    public GameScene Scene => _scene;

    /// <summary>Gets the number of layers created so far.</summary>
    public int LayerCount => _layerCount;

    /// <summary>Gets the configured maximum number of layers.</summary>
    public int LayerCapacity => _layerCapacity;

    /// <summary>Gets the number of root entities assigned to layers.</summary>
    public int MemberCount => _memberCount;

    /// <summary>Gets the configured maximum number of assigned root entities.</summary>
    public int MemberCapacity => _memberCapacity;

    /// <summary>Gets whether topology configuration has been frozen via <see cref="Freeze"/>.</summary>
    public bool IsFrozen => _frozen;

    /// <summary>
    /// Defines a new visual layer during configuration.
    /// </summary>
    /// <param name="initiallyActive">Whether the layer starts active when <see cref="Freeze"/> is called.</param>
    public SceneLayer CreateLayer(bool initiallyActive = true)
    {
        EnsureConfiguring();
        if (_layerCount >= _layerCapacity)
            throw new InvalidOperationException("SceneLayerController layer capacity has been reached.");

        int index = _layerCount++;
        _layerActive[index] = initiallyActive;
        return new SceneLayer(this, index);
    }

    /// <summary>
    /// Assigns a root <paramref name="entity"/> to <paramref name="layer"/> during configuration.
    /// Each root entity may belong to at most one layer in this controller; attached parts follow the root.
    /// </summary>
    public void Assign(SceneLayer layer, Entity entity)
    {
        EnsureConfiguring();
        int layerIndex = ValidateLayer(layer, nameof(layer));
        if (!_scene.Contains(entity))
            throw new ArgumentException("Expected an entity belonging to this controller's scene.", nameof(entity));
        if (_entityToSlot.ContainsKey(entity))
            throw new ArgumentException("Entity is already assigned to a layer in this controller.", nameof(entity));
        if (_memberCount >= _memberCapacity)
            throw new InvalidOperationException("SceneLayerController member capacity has been reached.");

        int slot = _memberCount++;
        _stagedEntities![slot] = entity;
        _stagedLayerIndices![slot] = layerIndex;
        _layerCounts![layerIndex]++;
        _entityToSlot.Add(entity, slot);
    }

    /// <summary>
    /// Freezes layer topology, compacts member storage for allocation-free switching, and applies
    /// initial effective visibility to all managed root entities.
    /// Call before <see cref="GameScene.Initialize"/> so inactive layers are hidden on the first frame.
    /// Calling <see cref="Freeze"/> when already frozen is a no-op.
    /// </summary>
    public void Freeze()
    {
        if (_frozen)
            return;

        var layerOffsets = new int[_layerCount + 1];
        var layerCounts = _layerCounts!;
        int running = 0;
        for (int i = 0; i < _layerCount; i++)
        {
            layerOffsets[i] = running;
            running += layerCounts[i];
        }
        layerOffsets[_layerCount] = running;

        var memberEntities = _memberCount == 0 ? [] : new Entity[_memberCount];
        var memberLayers = _memberCount == 0 ? [] : new int[_memberCount];
        var memberLocalVisible = _memberCount == 0 ? [] : new bool[_memberCount];

        // Reuse _layerCounts as per-layer write cursors during compaction.
        for (int i = 0; i < _layerCount; i++)
            layerCounts[i] = layerOffsets[i];

        var stagedEntities = _stagedEntities!;
        var stagedLayers = _stagedLayerIndices!;
        for (int i = 0; i < _memberCount; i++)
        {
            var entity = stagedEntities[i];
            int layerIndex = stagedLayers[i];
            int slot = layerCounts[layerIndex]++;
            bool isPresent = entity.IsValid;
            bool localVisible = isPresent && entity.Visible;

            memberEntities[slot] = entity;
            memberLayers[slot] = layerIndex;
            memberLocalVisible[slot] = localVisible;
            _entityToSlot[entity] = slot;

            if (isPresent)
                entity.Visible = localVisible && _layerActive[layerIndex];
        }

        _layerOffsets = layerOffsets;
        _memberEntities = memberEntities;
        _memberLayerIndices = memberLayers;
        _memberLocalVisible = memberLocalVisible;

        _layerCounts = null;
        _stagedEntities = null;
        _stagedLayerIndices = null;
        _frozen = true;
    }

    /// <summary>Gets whether <paramref name="layer"/> is currently active.</summary>
    public bool IsActive(SceneLayer layer)
    {
        int layerIndex = ValidateLayer(layer, nameof(layer));
        return _layerActive[layerIndex];
    }

    /// <summary>Gets the number of root entities assigned to <paramref name="layer"/>.</summary>
    public int GetEntityCount(SceneLayer layer)
    {
        int layerIndex = ValidateLayer(layer, nameof(layer));
        return _frozen
            ? _layerOffsets![layerIndex + 1] - _layerOffsets[layerIndex]
            : _layerCounts![layerIndex];
    }

    /// <summary>Gets whether <paramref name="entity"/> is assigned to any layer in this controller.</summary>
    public bool IsManaged(Entity entity) =>
        _scene.Contains(entity) && _entityToSlot.ContainsKey(entity);

    /// <summary>Attempts to retrieve the layer to which <paramref name="entity"/> is assigned.</summary>
    public bool TryGetLayer(Entity entity, out SceneLayer layer)
    {
        if (_scene.Contains(entity) && _entityToSlot.TryGetValue(entity, out int slot))
        {
            int layerIndex = _frozen ? _memberLayerIndices![slot] : _stagedLayerIndices![slot];
            layer = new SceneLayer(this, layerIndex);
            return true;
        }

        layer = default;
        return false;
    }

    /// <summary>
    /// Gets the local visibility of a managed <paramref name="entity"/>, independent of whether its layer is active.
    /// </summary>
    public bool IsLocalVisible(Entity entity)
    {
        int slot = ValidateManagedEntity(entity);
        return _frozen ? _memberLocalVisible![slot] : _scene.IsVisible(entity.Index);
    }

    /// <summary>
    /// Sets the local visibility of a managed <paramref name="entity"/>.
    /// When the entity's layer is active after <see cref="Freeze"/>, updates <see cref="Entity.Visible"/> immediately.
    /// When the layer is hidden, records the desired local state so it takes effect when the layer is shown.
    /// </summary>
    public void SetLocalVisible(Entity entity, bool visible)
    {
        int slot = ValidateManagedEntity(entity);
        if (!_frozen)
        {
            _scene.SetVisible(entity.Index, visible);
            return;
        }

        var localVisible = _memberLocalVisible!;
        if (localVisible[slot] == visible)
            return;

        localVisible[slot] = visible;
        if (_layerActive[_memberLayerIndices![slot]])
            _scene.SetVisible(entity.Index, visible);
    }

    /// <summary>
    /// Sets whether <paramref name="layer"/> is active. Idempotent when the layer is already in the requested state.
    /// Visits only root entities assigned to <paramref name="layer"/>.
    /// </summary>
    public void SetActive(SceneLayer layer, bool active)
    {
        EnsureFrozen();
        int layerIndex = ValidateLayer(layer, nameof(layer));
        ApplyLayerActive(layerIndex, active);
    }

    /// <summary>Activates <paramref name="layer"/> without changing other layers.</summary>
    public void Show(SceneLayer layer) => SetActive(layer, true);

    /// <summary>Deactivates <paramref name="layer"/> without changing other layers.</summary>
    public void Hide(SceneLayer layer) => SetActive(layer, false);

    /// <summary>
    /// Deactivates <paramref name="from"/> and activates <paramref name="to"/> in one validated operation.
    /// Validates both handles before modifying state. Switching a layer to itself ensures it is active
    /// (and is a no-op if already active). Visits only entities belonging to the involved layers.
    /// </summary>
    public void Switch(SceneLayer from, SceneLayer to)
    {
        EnsureFrozen();
        int fromIndex = ValidateLayer(from, nameof(from));
        int toIndex = ValidateLayer(to, nameof(to));

        if (fromIndex == toIndex)
        {
            ApplyLayerActive(toIndex, true);
            return;
        }

        ApplyLayerActive(fromIndex, false);
        ApplyLayerActive(toIndex, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyLayerActive(int layerIndex, bool active)
    {
        if (_layerActive[layerIndex] == active)
            return;

        _layerActive[layerIndex] = active;
        int start = _layerOffsets![layerIndex];
        int end = _layerOffsets[layerIndex + 1];
        var entities = _memberEntities!;
        var localVisible = _memberLocalVisible!;
        for (int i = start; i < end; i++)
        {
            if (localVisible[i] && _scene.Contains(entities[i]))
                _scene.SetVisible(entities[i].Index, active);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ValidateLayer(SceneLayer layer, string paramName)
    {
        if (!ReferenceEquals(layer.Owner, this) || (uint)layer.Index >= (uint)_layerCount)
            throw new ArgumentException("Expected a valid layer created by this controller.", paramName);
        return layer.Index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ValidateManagedEntity(Entity entity)
    {
        if (!_scene.Contains(entity) || !_entityToSlot.TryGetValue(entity, out int slot))
            throw new ArgumentException("Expected an entity assigned to this controller.", nameof(entity));
        return slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureConfiguring()
    {
        if (_frozen)
            throw new InvalidOperationException("SceneLayerController is frozen and cannot be reconfigured.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureFrozen()
    {
        if (!_frozen)
            throw new InvalidOperationException("Call Freeze() before changing layer visibility.");
    }
}
