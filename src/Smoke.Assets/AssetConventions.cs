using Smoke.Assets.Staging;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>
/// Regions of the underlying <c>Mesh_Body_Base</c> mesh hidden when covered by modular clothing to avoid clipping
/// and skip invisible triangles.
/// </summary>
[Flags]
public enum BodyMeshRegion : ushort
{
    None = 0,
    Chest = 1 << 0,
    Abdomen = 1 << 1,
    UpperArms = 1 << 2,
    Forearms = 1 << 3,
    Pelvis = 1 << 4,
    Thighs = 1 << 5,
    Calves = 1 << 6,
    Feet = 1 << 7,
    Scalp = 1 << 8,

    TorsoShortSleeve = Chest | Abdomen | UpperArms,
    TorsoLongSleeve = Chest | Abdomen | UpperArms | Forearms,
    FullPants = Pelvis | Thighs | Calves,
    AnkleBoots = Feet,
    TallBoots = Feet | Calves,
    All = Chest | Abdomen | UpperArms | Forearms | Pelvis | Thighs | Calves | Feet | Scalp
}

/// <summary>Local-space weapon sockets extracted from an imported GLB weapon.</summary>
public readonly struct WeaponSocketSet(
    Transform3 gripMain,
    Transform3 gripSupport,
    Transform3 muzzle,
    Transform3 ejection,
    Vector3? supportElbow = null)
{
    public static WeaponSocketSet Identity { get; } = new(
        Transform3.Identity,
        Transform3.Identity,
        Transform3.Identity,
        Transform3.Identity);

    public Transform3 GripMain { get; } = gripMain;
    public Transform3 GripSupport { get; } = gripSupport;
    public Transform3 Muzzle { get; } = muzzle;
    public Transform3 Ejection { get; } = ejection;
    public Vector3? SupportElbow { get; } = supportElbow;

    public WeaponSocketSet TransformToWorld(in Transform3 weaponWorldTransform) => new(
        GripMain.CombineWithParent(in weaponWorldTransform),
        GripSupport.CombineWithParent(in weaponWorldTransform),
        Muzzle.CombineWithParent(in weaponWorldTransform),
        Ejection.CombineWithParent(in weaponWorldTransform),
        SupportElbow is { } elbow ? Vector3.Transform(elbow, weaponWorldTransform.ToMatrix()) : null);
}

/// <summary>Standard glTF LOD tiers exported by the Blender asset pipeline.</summary>
public enum AssetLodLevel : byte
{
    Lod0 = 0,
    Lod1 = 1,
    Lod2 = 2
}

/// <summary>Canonical distance bands for LOD meshes per Smoke Engine art direction.</summary>
public static class AssetConventionRanges
{
    public static MeshDistanceRange Lod0 { get; } = new(0f, 15f);
    public static MeshDistanceRange Lod1 { get; } = new(15f, 35f);
    public static MeshDistanceRange Lod2 { get; } = new(35f, float.PositiveInfinity);
    public static MeshDistanceRange Unbounded { get; } = new(0f, float.PositiveInfinity);

    public static MeshDistanceRange ForLod(AssetLodLevel level) => level switch
    {
        AssetLodLevel.Lod0 => Lod0,
        AssetLodLevel.Lod1 => Lod1,
        AssetLodLevel.Lod2 => Lod2,
        _ => Unbounded
    };
}

/// <summary>Modular character sub-mesh categories recognized by node/mesh naming conventions.</summary>
public enum ModularMeshSlot : byte
{
    BodyBase = 0,
    Torso = 1,
    Legs = 2,
    Boots = 3,
    HeadAcc = 4,
    Backpack = 5,
    Other = 6
}

/// <summary>Bitmask of equipped modular garment and backpack slots.</summary>
[Flags]
public enum ModularMeshSlotMask : byte
{
    None = 0,
    Torso = 1 << 0,
    Legs = 1 << 1,
    Boots = 1 << 2,
    HeadAcc = 1 << 3,
    Backpack = 1 << 4,
    All = Torso | Legs | Boots | HeadAcc | Backpack
}

/// <summary>One imported visual mesh binding annotated with LOD range, triangle budget, and modular slot.</summary>
public readonly record struct AssetLodMesh(
    string NodeName,
    string BaseName,
    int NodeIndex,
    int MeshIndex,
    int? SkinIndex,
    AssetLodLevel LodLevel,
    MeshDistanceRange DistanceRange,
    int TriangleCount,
    ModularMeshSlot ModularSlot,
    BodyMeshRegion BodyRegions,
    byte AvailableLodMask);

/// <summary>Convex collider bounding box extracted from a <c>COL_*</c> node in a GLB asset.</summary>
public readonly record struct AssetColliderBox(
    string Name,
    int NodeIndex,
    int MeshIndex,
    Vector3 LocalCenter,
    Vector3 Size,
    Quaternion LocalOrientation,
    int TriangleCount,
    bool WithinConvexBudget);

/// <summary>Resolved socket or mechanical bone binding extracted from a glTF scene.</summary>
public readonly record struct AssetSocketBinding(
    string Name,
    int NodeIndex,
    int JointIndex,
    int ParentJointIndex,
    Transform3 LocalTransform,
    Transform3 BindModelTransform)
{
    public bool IsPresent => NodeIndex >= 0;

    public static AssetSocketBinding Missing(string name) =>
        new(name, -1, -1, -1, Transform3.Identity, Transform3.Identity);

    /// <summary>Evaluates the socket's model-space matrix given live animated <paramref name="jointModelTransforms"/>.</summary>
    public Matrix4x4 EvaluateModelMatrix(ReadOnlySpan<Matrix4x4> jointModelTransforms)
    {
        if (JointIndex >= 0 && (uint)JointIndex < (uint)jointModelTransforms.Length)
            return jointModelTransforms[JointIndex];
        if (ParentJointIndex >= 0 && (uint)ParentJointIndex < (uint)jointModelTransforms.Length)
            return LocalTransform.ToMatrix() * jointModelTransforms[ParentJointIndex];
        return BindModelTransform.ToMatrix();
    }
}

/// <summary>
/// Structured asset metadata extracted without reflection from a character GLB (LODs, <c>COL_*</c>,
/// mandatory sockets, and modular <c>Mesh_*</c> regions).
/// </summary>
public sealed class CharacterAssetDescriptor
{
    public const string HolsterPrimarySocketName = "Socket_Holster_Primary";
    public const string HolsterSecondarySocketName = "Socket_Holster_Secondary";
    public const string BeltMeleeSocketName = "Socket_Belt_Melee";
    public const string BeltFlashlightSocketName = "Socket_Belt_Flashlight";
    public const string FlashlightEmitterSocketName = "Socket_Flashlight_Emitter";
    public const string BackpackSocketName = "Socket_Backpack";
    public const string HandRSocketName = "Socket_Hand_R";
    public const string HandLSocketName = "Socket_Hand_L";
    public const string HeadlightLeftSocketName = "Socket_Headlight_L";
    public const string HeadlightRightSocketName = "Socket_Headlight_R";
    public const string HeadlightCenterSocketName = "Socket_Headlight";

    private readonly AssetLodMesh[] _lodMeshes;
    private readonly AssetColliderBox[] _colliders;

    private CharacterAssetDescriptor(
        string name,
        int? skinIndex,
        AssetLodMesh[] lodMeshes,
        AssetColliderBox[] colliders,
        AssetSocketBinding holsterPrimary,
        AssetSocketBinding holsterSecondary,
        AssetSocketBinding beltMelee,
        AssetSocketBinding backpack,
        AssetSocketBinding handR,
        AssetSocketBinding handL,
        int lod0TriangleCount)
    {
        Name = name;
        SkinIndex = skinIndex;
        _lodMeshes = lodMeshes;
        _colliders = colliders;
        HolsterPrimary = holsterPrimary;
        HolsterSecondary = holsterSecondary;
        BeltMelee = beltMelee;
        Backpack = backpack;
        HandR = handR;
        HandL = handL;
        Lod0TriangleCount = lod0TriangleCount;
    }

    public string Name { get; }
    public int? SkinIndex { get; }
    public ReadOnlyMemory<AssetLodMesh> LodMeshes => _lodMeshes;
    public ReadOnlyMemory<AssetColliderBox> Colliders => _colliders;
    public AssetSocketBinding HolsterPrimary { get; }
    public AssetSocketBinding HolsterSecondary { get; }
    public AssetSocketBinding BeltMelee { get; }
    public AssetSocketBinding Backpack { get; }
    public AssetSocketBinding HandR { get; }
    public AssetSocketBinding HandL { get; }
    public int Lod0TriangleCount { get; }

    public bool HasAllMandatorySockets =>
        HolsterPrimary.IsPresent &&
        HolsterSecondary.IsPresent &&
        BeltMelee.IsPresent &&
        Backpack.IsPresent &&
        HandR.IsPresent &&
        HandL.IsPresent;

    public static bool IsBodyBaseMeshVisible(in AssetLodMesh mesh, BodyMeshRegion hiddenBodyRegions) =>
        mesh.ModularSlot != ModularMeshSlot.BodyBase || (mesh.BodyRegions & ~hiddenBodyRegions) != BodyMeshRegion.None;

    /// <summary>
    /// Writes the visible sub-meshes for <paramref name="lodLevel"/> into <paramref name="destination"/> with zero allocations,
    /// automatically hiding <c>Mesh_Body_Base*</c> sub-meshes covered by <paramref name="hiddenBodyRegions"/>.
    /// </summary>
    public int FillVisibleMeshes(
        AssetLodLevel lodLevel,
        BodyMeshRegion hiddenBodyRegions,
        ModularMeshSlotMask equippedSlots,
        Span<AssetLodMesh> destination)
    {
        var count = 0;
        for (var i = 0; i < _lodMeshes.Length && count < destination.Length; i++)
        {
            ref readonly var mesh = ref _lodMeshes[i];
            if (ResolveSelectedLod(mesh.AvailableLodMask, lodLevel) != mesh.LodLevel)
                continue;

            if (!IsSlotVisible(in mesh, hiddenBodyRegions, equippedSlots))
                continue;

            destination[count++] = mesh;
        }
        return count;
    }

    public AssetSocketBinding FindSocket(string socketName) => socketName switch
    {
        HolsterPrimarySocketName => HolsterPrimary,
        HolsterSecondarySocketName => HolsterSecondary,
        BeltMeleeSocketName => BeltMelee,
        BackpackSocketName => Backpack,
        HandRSocketName => HandR,
        HandLSocketName => HandL,
        _ => AssetSocketBinding.Missing(socketName)
    };

    public static CharacterAssetDescriptor Extract(ImportedScene scene, int skinIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var nodes = scene.Nodes.Span;
        var meshes = scene.Meshes.Span;
        int? resolvedSkin = scene.Skins.Length > 0 && (uint)skinIndex < (uint)scene.Skins.Length ? skinIndex : null;
        var jointOfNode = AssetExtractionHelpers.BuildJointLookup(scene, resolvedSkin);
        var worldMatrices = AssetExtractionHelpers.ComputeWorldMatrices(nodes);

        var lodEntries = new List<AssetLodMesh>();
        var colliders = new List<AssetColliderBox>();

        var holsterPrimary = AssetSocketBinding.Missing(HolsterPrimarySocketName);
        var holsterSecondary = AssetSocketBinding.Missing(HolsterSecondarySocketName);
        var beltMelee = AssetSocketBinding.Missing(BeltMeleeSocketName);
        var backpack = AssetSocketBinding.Missing(BackpackSocketName);
        var handR = AssetSocketBinding.Missing(HandRSocketName);
        var handL = AssetSocketBinding.Missing(HandLSocketName);

        for (var nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
        {
            var node = nodes[nodeIndex];

            switch (node.Name)
            {
                case HolsterPrimarySocketName:
                    holsterPrimary = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case HolsterSecondarySocketName:
                    holsterSecondary = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case BeltMeleeSocketName:
                    beltMelee = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case BackpackSocketName:
                    backpack = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case HandRSocketName:
                    handR = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case HandLSocketName:
                    handL = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
            }

            if (node.MeshIndex is not int meshIndex)
                continue;

            var mesh = meshes[meshIndex];
            if (AssetExtractionHelpers.IsColliderName(node.Name, mesh.Name))
            {
                colliders.Add(AssetExtractionHelpers.ExtractColliderBox(node.Name, nodeIndex, meshIndex, mesh, worldMatrices[nodeIndex]));
                continue;
            }

            var (baseName, lodLevel, hasExplicitSuffix) = AssetExtractionHelpers.ParseLodName(node.Name, mesh.Name);
            var (slot, regions) = AssetExtractionHelpers.ClassifyModularMesh(baseName);
            var triCount = mesh.Indices.Length / 3;
            var range = hasExplicitSuffix ? AssetConventionRanges.ForLod(lodLevel) : AssetConventionRanges.Unbounded;
            lodEntries.Add(new AssetLodMesh(
                node.Name,
                baseName,
                nodeIndex,
                meshIndex,
                node.SkinIndex,
                lodLevel,
                range,
                triCount,
                slot,
                regions,
                AvailableLodMask: (byte)(1 << (int)lodLevel)));
        }

        AssetExtractionHelpers.PopulateAvailableLodMasks(lodEntries);
        var lod0Tris = AssetExtractionHelpers.CountLod0Triangles(lodEntries);

        return new CharacterAssetDescriptor(
            scene.Name,
            resolvedSkin,
            [.. lodEntries],
            [.. colliders],
            holsterPrimary,
            holsterSecondary,
            beltMelee,
            backpack,
            handR,
            handL,
            lod0Tris);
    }

    private static bool IsSlotVisible(
        in AssetLodMesh mesh,
        BodyMeshRegion hiddenBodyRegions,
        ModularMeshSlotMask equippedSlots) => mesh.ModularSlot switch
        {
            ModularMeshSlot.BodyBase => IsBodyBaseMeshVisible(in mesh, hiddenBodyRegions),
            ModularMeshSlot.Torso => (equippedSlots & ModularMeshSlotMask.Torso) != 0,
            ModularMeshSlot.Legs => (equippedSlots & ModularMeshSlotMask.Legs) != 0,
            ModularMeshSlot.Boots => (equippedSlots & ModularMeshSlotMask.Boots) != 0,
            ModularMeshSlot.HeadAcc => (equippedSlots & ModularMeshSlotMask.HeadAcc) != 0,
            ModularMeshSlot.Backpack => (equippedSlots & ModularMeshSlotMask.Backpack) != 0,
            _ => true
        };

    private static AssetLodLevel ResolveSelectedLod(byte availableMask, AssetLodLevel requested)
    {
        var reqBit = 1 << (int)requested;
        if ((availableMask & reqBit) != 0)
            return requested;

        for (var level = (int)requested - 1; level >= 0; level--)
        {
            if ((availableMask & (1 << level)) != 0)
                return (AssetLodLevel)level;
        }

        for (var level = (int)requested + 1; level <= 2; level++)
        {
            if ((availableMask & (1 << level)) != 0)
                return (AssetLodLevel)level;
        }

        return AssetLodLevel.Lod0;
    }
}

/// <summary>
/// Structured asset metadata extracted without reflection from a weapon GLB (LODs, <c>COL_*</c>,
/// <see cref="WeaponSocketSet"/>, and mechanical bones).
/// </summary>
public sealed class WeaponAssetDescriptor
{
    public const string GripMainSocketName = "Socket_Grip_Main";
    public const string StockContactSocketName = "Socket_Stock_Contact";
    public const string AimReferenceSocketName = "Socket_Aim_Reference";
    public const string GripSupportSocketName = "Socket_Grip_Support";
    public const string SupportElbowSocketName = "Socket_Grip_Support_Elbow";
    public const string MuzzleSocketName = "Socket_Muzzle";
    public const string EjectionSocketName = "Socket_Ejection";

    public const string TriggerBoneName = "Bone_Trigger";
    public const string PumpBoneName = "Bone_Pump";
    public const string CylinderBoneName = "Bone_Cylinder";
    public const string BoltBoneName = "Bone_Bolt";
    public const string MagazineBoneName = "Bone_Magazine";
    public const string ShellEjectorBoneName = "Bone_ShellEjector";
    public const string HammerBoneName = "Bone_Hammer";

    private readonly AssetLodMesh[] _lodMeshes;
    private readonly AssetColliderBox[] _colliders;

    private WeaponAssetDescriptor(
        string name,
        int? skinIndex,
        AssetLodMesh[] lodMeshes,
        AssetColliderBox[] colliders,
        AssetSocketBinding gripMain,
        AssetSocketBinding gripSupport,
        AssetSocketBinding muzzle,
        AssetSocketBinding ejection,
        AssetSocketBinding triggerBone,
        AssetSocketBinding pumpBone,
        AssetSocketBinding cylinderBone,
        AssetSocketBinding boltBone,
        AssetSocketBinding magazineBone,
        AssetSocketBinding shellEjectorBone,
        AssetSocketBinding hammerBone,
        int lod0TriangleCount,
        AssetSocketBinding stockContact,
        AssetSocketBinding aimReference,
        AssetSocketBinding supportElbow)
    {
        Name = name;
        SkinIndex = skinIndex;
        _lodMeshes = lodMeshes;
        _colliders = colliders;
        GripMain = gripMain;
        GripSupport = gripSupport;
        Muzzle = muzzle;
        Ejection = ejection;
        Sockets = new WeaponSocketSet(
            gripMain.IsPresent ? gripMain.BindModelTransform : Transform3.Identity,
            gripSupport.IsPresent ? gripSupport.BindModelTransform : Transform3.Identity,
            muzzle.IsPresent ? muzzle.BindModelTransform : Transform3.Identity,
            ejection.IsPresent ? ejection.BindModelTransform : Transform3.Identity,
            supportElbow.IsPresent ? supportElbow.BindModelTransform.Position : null);
        TriggerBone = triggerBone;
        PumpBone = pumpBone;
        CylinderBone = cylinderBone;
        BoltBone = boltBone;
        MagazineBone = magazineBone;
        ShellEjectorBone = shellEjectorBone;
        HammerBone = hammerBone;
        Lod0TriangleCount = lod0TriangleCount;
        StockContact = stockContact;
        AimReference = aimReference;
    }

    public string Name { get; }
    public int? SkinIndex { get; }
    public ReadOnlyMemory<AssetLodMesh> LodMeshes => _lodMeshes;
    public ReadOnlyMemory<AssetColliderBox> Colliders => _colliders;
    public AssetSocketBinding GripMain { get; }
    public AssetSocketBinding GripSupport { get; }
    public AssetSocketBinding Muzzle { get; }
    public AssetSocketBinding Ejection { get; }
    public AssetSocketBinding StockContact { get; }
    public AssetSocketBinding AimReference { get; }
    public WeaponSocketSet Sockets { get; }
    public AssetSocketBinding TriggerBone { get; }
    public AssetSocketBinding PumpBone { get; }
    public AssetSocketBinding CylinderBone { get; }
    public AssetSocketBinding BoltBone { get; }
    public AssetSocketBinding MagazineBone { get; }
    public AssetSocketBinding ShellEjectorBone { get; }
    public AssetSocketBinding HammerBone { get; }
    public int Lod0TriangleCount { get; }

    public bool HasAllMandatorySockets =>
        GripMain.IsPresent &&
        GripSupport.IsPresent &&
        Muzzle.IsPresent &&
        Ejection.IsPresent;

    public int FillLodMeshes(AssetLodLevel lodLevel, Span<AssetLodMesh> destination)
    {
        var count = 0;
        for (var i = 0; i < _lodMeshes.Length && count < destination.Length; i++)
        {
            ref readonly var mesh = ref _lodMeshes[i];
            if (mesh.LodLevel == lodLevel || (mesh.AvailableLodMask & (1 << (int)lodLevel)) == 0 && mesh.LodLevel == AssetLodLevel.Lod0)
                destination[count++] = mesh;
        }
        return count;
    }

    public static WeaponAssetDescriptor Extract(ImportedScene scene, int skinIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var nodes = scene.Nodes.Span;
        var meshes = scene.Meshes.Span;
        int? resolvedSkin = scene.Skins.Length > 0 && (uint)skinIndex < (uint)scene.Skins.Length ? skinIndex : null;
        var jointOfNode = AssetExtractionHelpers.BuildJointLookup(scene, resolvedSkin);
        var worldMatrices = AssetExtractionHelpers.ComputeWorldMatrices(nodes);

        var lodEntries = new List<AssetLodMesh>();
        var colliders = new List<AssetColliderBox>();

        var gripMain = AssetSocketBinding.Missing(GripMainSocketName);
        var stockContact = AssetSocketBinding.Missing(StockContactSocketName);
        var aimReference = AssetSocketBinding.Missing(AimReferenceSocketName);
        var gripSupport = AssetSocketBinding.Missing(GripSupportSocketName);
        var supportElbow = AssetSocketBinding.Missing(SupportElbowSocketName);
        var muzzle = AssetSocketBinding.Missing(MuzzleSocketName);
        var ejection = AssetSocketBinding.Missing(EjectionSocketName);
        var triggerBone = AssetSocketBinding.Missing(TriggerBoneName);
        var pumpBone = AssetSocketBinding.Missing(PumpBoneName);
        var cylinderBone = AssetSocketBinding.Missing(CylinderBoneName);
        var boltBone = AssetSocketBinding.Missing(BoltBoneName);
        var magazineBone = AssetSocketBinding.Missing(MagazineBoneName);
        var shellEjectorBone = AssetSocketBinding.Missing(ShellEjectorBoneName);
        var hammerBone = AssetSocketBinding.Missing(HammerBoneName);

        for (var nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
        {
            var node = nodes[nodeIndex];

            switch (node.Name)
            {
                case GripMainSocketName:
                    gripMain = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case StockContactSocketName:
                    stockContact = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case AimReferenceSocketName:
                    aimReference = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case GripSupportSocketName:
                    gripSupport = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case SupportElbowSocketName:
                    supportElbow = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case MuzzleSocketName:
                    muzzle = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case EjectionSocketName:
                    ejection = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case TriggerBoneName:
                    triggerBone = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case PumpBoneName:
                    pumpBone = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case CylinderBoneName:
                    cylinderBone = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case BoltBoneName:
                    boltBone = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case MagazineBoneName:
                    magazineBone = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case ShellEjectorBoneName:
                    shellEjectorBone = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
                case HammerBoneName:
                    hammerBone = AssetExtractionHelpers.CreateSocketBinding(node.Name, nodeIndex, nodes, worldMatrices, jointOfNode);
                    break;
            }

            if (node.MeshIndex is not int meshIndex)
                continue;

            var mesh = meshes[meshIndex];
            if (AssetExtractionHelpers.IsColliderName(node.Name, mesh.Name))
            {
                colliders.Add(AssetExtractionHelpers.ExtractColliderBox(node.Name, nodeIndex, meshIndex, mesh, worldMatrices[nodeIndex]));
                continue;
            }

            var (baseName, lodLevel, hasExplicitSuffix) = AssetExtractionHelpers.ParseLodName(node.Name, mesh.Name);
            var triCount = mesh.Indices.Length / 3;
            var range = hasExplicitSuffix ? AssetConventionRanges.ForLod(lodLevel) : AssetConventionRanges.Unbounded;
            lodEntries.Add(new AssetLodMesh(
                node.Name,
                baseName,
                nodeIndex,
                meshIndex,
                node.SkinIndex,
                lodLevel,
                range,
                triCount,
                ModularMeshSlot.Other,
                BodyMeshRegion.None,
                AvailableLodMask: (byte)(1 << (int)lodLevel)));
        }

        AssetExtractionHelpers.PopulateAvailableLodMasks(lodEntries);
        var lod0Tris = AssetExtractionHelpers.CountLod0Triangles(lodEntries);

        return new WeaponAssetDescriptor(
            scene.Name,
            resolvedSkin,
            [.. lodEntries],
            [.. colliders],
            gripMain,
            gripSupport,
            muzzle,
            ejection,
            triggerBone,
            pumpBone,
            cylinderBone,
            boltBone,
            magazineBone,
            shellEjectorBone,
            hammerBone,
            lod0Tris,
            stockContact,
            aimReference,
            supportElbow);
    }
}

internal static class AssetExtractionHelpers
{
    public static Dictionary<int, int>? BuildJointLookup(ImportedScene scene, int? skinIndex)
    {
        if (skinIndex is not int resolved)
            return null;

        var joints = scene.Skins.Span[resolved].Joints.Span;
        var map = new Dictionary<int, int>(joints.Length);
        for (var i = 0; i < joints.Length; i++)
            map[joints[i]] = i;
        return map;
    }

    public static Matrix4x4[] ComputeWorldMatrices(ReadOnlySpan<ImportedSceneNode> nodes)
    {
        var world = new Matrix4x4[nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
        {
            world[i] = nodes[i].ParentIndex is int parent
                ? nodes[i].LocalTransform * world[parent]
                : nodes[i].LocalTransform;
        }
        return world;
    }

    public static AssetSocketBinding CreateSocketBinding(
        string name,
        int nodeIndex,
        ReadOnlySpan<ImportedSceneNode> nodes,
        ReadOnlySpan<Matrix4x4> worldMatrices,
        Dictionary<int, int>? jointOfNode)
    {
        var jointIndex = -1;
        var parentJointIndex = -1;
        if (jointOfNode is not null)
        {
            if (jointOfNode.TryGetValue(nodeIndex, out var directJoint))
                jointIndex = directJoint;

            var ancestor = nodes[nodeIndex].ParentIndex;
            while (ancestor is int aIdx)
            {
                if (jointOfNode.TryGetValue(aIdx, out var foundParentJoint))
                {
                    parentJointIndex = foundParentJoint;
                    break;
                }
                ancestor = nodes[aIdx].ParentIndex;
            }
        }

        var localTransform = DecomposeOrIdentity(nodes[nodeIndex].LocalTransform);
        if (jointIndex < 0 && parentJointIndex >= 0 && nodes[nodeIndex].ParentIndex is int directParent)
        {
            // Fold any intermediate non-joint nodes between the socket and its nearest joint ancestor.
            var rel = nodes[nodeIndex].LocalTransform;
            var cursor = directParent;
            while (cursor >= 0 && (!jointOfNode!.TryGetValue(cursor, out var j) || j != parentJointIndex))
            {
                rel *= nodes[cursor].LocalTransform;
                cursor = nodes[cursor].ParentIndex ?? -1;
            }
            localTransform = DecomposeOrIdentity(rel);
        }

        var bindModelTransform = DecomposeOrIdentity(worldMatrices[nodeIndex]);
        return new AssetSocketBinding(name, nodeIndex, jointIndex, parentJointIndex, localTransform, bindModelTransform);
    }

    public static bool IsColliderName(string nodeName, string meshName) =>
        nodeName.StartsWith("COL_", StringComparison.OrdinalIgnoreCase) ||
        meshName.StartsWith("COL_", StringComparison.OrdinalIgnoreCase);

    public static (string BaseName, AssetLodLevel LodLevel, bool HasExplicitSuffix) ParseLodName(string nodeName, string meshName)
    {
        var candidate = !string.IsNullOrWhiteSpace(nodeName) ? nodeName : meshName;
        if (candidate.EndsWith("_LOD0", StringComparison.OrdinalIgnoreCase))
            return (candidate[..^5], AssetLodLevel.Lod0, true);
        if (candidate.EndsWith("_LOD1", StringComparison.OrdinalIgnoreCase))
            return (candidate[..^5], AssetLodLevel.Lod1, true);
        if (candidate.EndsWith("_LOD2", StringComparison.OrdinalIgnoreCase))
            return (candidate[..^5], AssetLodLevel.Lod2, true);

        if (meshName.EndsWith("_LOD0", StringComparison.OrdinalIgnoreCase))
            return (meshName[..^5], AssetLodLevel.Lod0, true);
        if (meshName.EndsWith("_LOD1", StringComparison.OrdinalIgnoreCase))
            return (meshName[..^5], AssetLodLevel.Lod1, true);
        if (meshName.EndsWith("_LOD2", StringComparison.OrdinalIgnoreCase))
            return (meshName[..^5], AssetLodLevel.Lod2, true);

        return (candidate, AssetLodLevel.Lod0, false);
    }

    public static (ModularMeshSlot Slot, BodyMeshRegion Regions) ClassifyModularMesh(string baseName)
    {
        if (baseName.StartsWith("Mesh_Body_Base", StringComparison.OrdinalIgnoreCase))
            return (ModularMeshSlot.BodyBase, ParseBodyBaseRegions(baseName));

        if (baseName.StartsWith("Mesh_Torso_", StringComparison.OrdinalIgnoreCase))
        {
            var shortSleeve = baseName.Contains("Short", StringComparison.OrdinalIgnoreCase) ||
                              baseName.Contains("Vest", StringComparison.OrdinalIgnoreCase) ||
                              baseName.Contains("Tank", StringComparison.OrdinalIgnoreCase);
            return (ModularMeshSlot.Torso, shortSleeve ? BodyMeshRegion.TorsoShortSleeve : BodyMeshRegion.TorsoLongSleeve);
        }

        if (baseName.StartsWith("Mesh_Legs_", StringComparison.OrdinalIgnoreCase))
            return (ModularMeshSlot.Legs, BodyMeshRegion.FullPants);

        if (baseName.StartsWith("Mesh_Boots_", StringComparison.OrdinalIgnoreCase))
        {
            var ankle = baseName.Contains("Ankle", StringComparison.OrdinalIgnoreCase) ||
                        baseName.Contains("Shoe", StringComparison.OrdinalIgnoreCase);
            return (ModularMeshSlot.Boots, ankle ? BodyMeshRegion.AnkleBoots : BodyMeshRegion.TallBoots);
        }

        if (baseName.StartsWith("Mesh_HeadAcc_", StringComparison.OrdinalIgnoreCase))
            return (ModularMeshSlot.HeadAcc, BodyMeshRegion.Scalp);

        if (baseName.StartsWith("Mesh_Backpack_", StringComparison.OrdinalIgnoreCase))
            return (ModularMeshSlot.Backpack, BodyMeshRegion.None);

        return (ModularMeshSlot.Other, BodyMeshRegion.None);
    }

    public static AssetColliderBox ExtractColliderBox(
        string nodeName,
        int nodeIndex,
        int meshIndex,
        ImportedMesh mesh,
        in Matrix4x4 worldMatrix)
    {
        var vertices = mesh.Vertices.Span;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var i = 0; i < vertices.Length; i++)
        {
            var p = new Vector3(vertices[i].X, vertices[i].Y, vertices[i].Z);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        if (vertices.Length == 0)
        {
            min = Vector3.Zero;
            max = Vector3.One;
        }

        var localCenter = (min + max) * 0.5f;
        var localSize = Vector3.Max(max - min, new Vector3(0.01f));

        var transform = DecomposeOrIdentity(worldMatrix);
        var modelCenter = Vector3.Transform(localCenter, worldMatrix);
        var modelSize = Vector3.Max(Vector3.Abs(transform.Scale) * localSize, new Vector3(0.01f));
        var triCount = mesh.Indices.Length / 3;

        return new AssetColliderBox(
            nodeName,
            nodeIndex,
            meshIndex,
            modelCenter,
            modelSize,
            transform.Orientation,
            triCount,
            triCount <= DetailTierExtensions.MaxConvexColliderTriangles);
    }

    public static void PopulateAvailableLodMasks(List<AssetLodMesh> entries)
    {
        var masks = new Dictionary<string, byte>(entries.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            masks.TryGetValue(entry.BaseName, out var mask);
            masks[entry.BaseName] = (byte)(mask | entry.AvailableLodMask);
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            entries[i] = entry with { AvailableLodMask = masks[entry.BaseName] };
        }
    }

    public static int CountLod0Triangles(List<AssetLodMesh> entries)
    {
        var total = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].LodLevel == AssetLodLevel.Lod0)
                total += entries[i].TriangleCount;
        }
        return total;
    }

    private static BodyMeshRegion ParseBodyBaseRegions(string baseName)
    {
        var regions = BodyMeshRegion.None;
        if (baseName.Contains("Chest", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.Chest;
        if (baseName.Contains("Torso", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.Chest | BodyMeshRegion.Abdomen;
        if (baseName.Contains("Abdomen", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.Abdomen;
        if (baseName.Contains("UpperArm", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.UpperArms;
        if (baseName.Contains("Forearm", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.Forearms;
        else if (baseName.Contains("Arms", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.UpperArms | BodyMeshRegion.Forearms;
        if (baseName.Contains("Pelvis", StringComparison.OrdinalIgnoreCase) ||
            baseName.Contains("Hip", StringComparison.OrdinalIgnoreCase))
        {
            regions |= BodyMeshRegion.Pelvis;
        }
        if (baseName.Contains("Thigh", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.Thighs;
        if (baseName.Contains("Calf", StringComparison.OrdinalIgnoreCase) ||
            baseName.Contains("Calves", StringComparison.OrdinalIgnoreCase) ||
            baseName.Contains("Shin", StringComparison.OrdinalIgnoreCase))
        {
            regions |= BodyMeshRegion.Calves;
        }
        if (baseName.Contains("Legs", StringComparison.OrdinalIgnoreCase))
            regions |= BodyMeshRegion.Pelvis | BodyMeshRegion.Thighs | BodyMeshRegion.Calves;
        if (baseName.Contains("Feet", StringComparison.OrdinalIgnoreCase) ||
            baseName.Contains("Foot", StringComparison.OrdinalIgnoreCase))
        {
            regions |= BodyMeshRegion.Feet;
        }
        if (baseName.Contains("Scalp", StringComparison.OrdinalIgnoreCase) ||
            baseName.Contains("Head", StringComparison.OrdinalIgnoreCase))
        {
            regions |= BodyMeshRegion.Scalp;
        }

        return regions == BodyMeshRegion.None ? BodyMeshRegion.All : regions;
    }

    private static Transform3 DecomposeOrIdentity(in Matrix4x4 matrix)
    {
        if (!Matrix4x4.Decompose(matrix, out var scale, out var rotation, out var translation))
            return Transform3.Identity;
        if (rotation.LengthSquared() < 1e-12f)
            rotation = Quaternion.Identity;
        else
            rotation = Quaternion.Normalize(rotation);
        return new Transform3(translation, rotation, scale);
    }
}
