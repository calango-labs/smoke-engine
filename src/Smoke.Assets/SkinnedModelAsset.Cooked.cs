using Smoke.Animation;
using Smoke.Core;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Assets;

public sealed partial class SkinnedModelAsset
{
    /// <summary>Extension of a cooked character, which holds the model, skeleton, clips and sockets in one file.</summary>
    public const string CookedExtension = ".smchar";

    private const int CookedVersion = 1;
    private const int MaximumSockets = 65_536;
    private const int MaximumAnimationBytes = 512 * 1024 * 1024;

    /// <summary>Loads a cooked <c>.smchar</c> character without referencing GLB or image importers.</summary>
    /// <param name="path">The file written by <see cref="WriteCookedAsync"/> or <c>smoke character cook</c>.</param>
    /// <param name="profile">The names of the humanoid joints. The file does not store it.</param>
    /// <exception cref="InvalidDataException">The file is not a cooked character, is corrupt or has another version.</exception>
    public static SkinnedModelAsset LoadCooked(string path, HumanoidRigProfile? profile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var archive = ZipFile.OpenRead(path);
        try
        {
            return ReadCooked(archive, profile);
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or EndOfStreamException or OverflowException)
        {
            throw new InvalidDataException($"The cooked character '{path}' is corrupt: {exception.Message}", exception);
        }
    }

    /// <summary>Writes a cooked <c>.smchar</c>. Images that are already cooked, such as those of a loaded character, are stored as they are.</summary>
    /// <param name="path">The file to create or replace.</param>
    /// <param name="cancellationToken">Stops the write and keeps the previous file.</param>
    /// <param name="compressTextures">Compresses textures for the GPU, which reduces video memory and color precision.</param>
    public Task WriteCookedAsync(string path, CancellationToken cancellationToken, bool compressTextures = false)
    {
        return AtomicFile.ReplaceAsync(path, (stream, token) =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            WriteCooked(archive, compressTextures, token);
            return Task.CompletedTask;
        }, cancellationToken: cancellationToken);
    }

    private void WriteCooked(ZipArchive archive, bool compressTextures, CancellationToken cancellationToken)
    {
        var lods = Mesh.Lods.Span;
        var morphs = Mesh.Mesh.MorphTargets;
        var metadata = new CookedCharacterMetadata(CookedVersion, BoundsMargin,
            [AnimatedBounds.Min.X, AnimatedBounds.Min.Y, AnimatedBounds.Min.Z, AnimatedBounds.Max.X, AnimatedBounds.Max.Y, AnimatedBounds.Max.Z],
            [.. _sockets.Select(static socket => socket.Name)],
            [.. Mesh.Lods.ToArray().Select(static lod => new CookedSkinnedLod(lod.ScreenSize, lod.Primitives.ToArray()))],
            morphs?.Targets.ToArray().Select(static target => target.Name).ToArray(), morphs?.DefaultWeights.ToArray());
        using (var entry = StaticModelAsset.CreateEntry(archive, "character.json", CompressionLevel.Fastest))
            JsonSerializer.Serialize(entry, metadata, AssetJsonContext.Default.CookedCharacterMetadata);

        new StaticModelAsset(Mesh.Mesh, _images, _textures).WriteEntries(archive, compressTextures, cancellationToken);
        StaticModelAsset.WriteArray(archive, "weights.bin", Mesh.Weights.Span);
        for (var index = 0; index < lods.Length; index++)
            StaticModelAsset.WriteArray(archive, $"skin.lod{index + 1}.indices.bin", lods[index].Indices.Span);
        for (var index = 0; index < morphs?.TargetCount; index++)
            StaticModelAsset.WriteArray(archive, $"morphs/{index}.bin", morphs.Targets.Span[index].Deltas.Span);
        StaticModelAsset.WriteArray<CookedSocket>(archive, "sockets.bin", [.. _sockets.Select(static socket => new CookedSocket(
            socket.NodeIndex, socket.JointIndex, socket.ParentJointIndex, socket.LocalTransform, socket.BindModelTransform))]);

        using var animation = StaticModelAsset.CreateEntry(archive, "animation.smanim", CompressionLevel.NoCompression);
        new AnimationPack(Skeleton, [.. _clips.Select(static clip => clip.Name)], _clips).Write(animation);
    }

    private static SkinnedModelAsset ReadCooked(ZipArchive archive, HumanoidRigProfile? profile)
    {
        CookedCharacterMetadata? metadata;
        using (var entry = StaticModelAsset.GetEntry(archive, "character.json", StaticModelAsset.MaximumMetadataBytes).Open())
            metadata = JsonSerializer.Deserialize(entry, AssetJsonContext.Default.CookedCharacterMetadata);
        if (metadata is not { Version: CookedVersion, Bounds.Length: 6, SocketNames.Length: <= MaximumSockets, Lods.Length: <= SkinnedMeshData.MaximumLods } ||
            metadata.MorphTargetNames is { Length: 0 or > MorphTargetSet.MaximumTargets })
            throw new InvalidDataException("The cooked character has missing or unsupported metadata.");

        var body = StaticModelAsset.ReadEntries(archive);
        var mesh = body.Mesh;
        var vertexCount = mesh.Vertices.Length;
        if (metadata.MorphTargetNames is { } morphNames)
        {
            var targets = new MorphTarget[morphNames.Length];
            for (var index = 0; index < targets.Length; index++)
                targets[index] = MorphTarget.CreateFromOwnedArray(morphNames[index], Read<MorphTargetDelta>($"morphs/{index}.bin", vertexCount));
            mesh = mesh.WithMorphTargets(MorphTargetSet.CreateFromOwnedArrays(vertexCount, targets, metadata.MorphDefaultWeights));
        }

        var animationEntry = StaticModelAsset.GetEntry(archive, "animation.smanim", MaximumAnimationBytes);
        var animationBytes = new byte[(int)animationEntry.Length];
        using (var stream = animationEntry.Open())
            stream.ReadExactly(animationBytes);
        var pack = AnimationPack.Read(animationBytes, profile);

        var skinned = SkinnedMeshData.CreateFromOwnedArrays(mesh, Read<MeshSkinWeights>("weights.bin", vertexCount), pack.Skeleton.JointCount);
        var lods = new SkinnedMeshLod[metadata.Lods.Length];
        for (var index = 0; index < lods.Length; index++)
            lods[index] = new(metadata.Lods[index].ScreenSize, Read<uint>($"skin.lod{index + 1}.indices.bin", mesh.Indices.Length), metadata.Lods[index].Primitives);
        if (lods.Length > 0)
            skinned = skinned.WithLods(lods);

        var names = metadata.SocketNames;
        var bindings = Read<CookedSocket>("sockets.bin", names.Length);
        if (bindings.Length != names.Length)
            throw new InvalidDataException("The cooked character has a different number of sockets and socket names.");
        var sockets = new AssetSocketBinding[names.Length];
        for (var index = 0; index < sockets.Length; index++)
        {
            ref readonly var socket = ref bindings[index];
            sockets[index] = new(names[index], socket.NodeIndex, socket.JointIndex, socket.ParentJointIndex, socket.LocalTransform, socket.BindModelTransform);
        }

        var bounds = metadata.Bounds;
        return new(metadata.BoundsMargin, skinned, pack.Skeleton, body.Images, body.Textures, pack.Clips.ToArray(), sockets,
            new BoundingBox3(new Vector3(bounds.AsSpan(0, 3)), new Vector3(bounds.AsSpan(3, 3))));

        T[] Read<T>(string name, int maximumCount) where T : unmanaged =>
            StaticModelAsset.ReadArray<T>(archive, name, maximumCount, StaticModelAsset.CookedVersion);
    }

    private readonly record struct CookedSocket(int NodeIndex, int JointIndex, int ParentJointIndex, Transform3 LocalTransform, Transform3 BindModelTransform);
}

internal sealed record CookedCharacterMetadata(int Version, float BoundsMargin, float[] Bounds, string[] SocketNames, CookedSkinnedLod[] Lods,
    string[]? MorphTargetNames = null, float[]? MorphDefaultWeights = null);

internal sealed record CookedSkinnedLod(float ScreenSize, MeshPrimitive[] Primitives);
