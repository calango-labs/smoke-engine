using Smoke.Animation;
using Smoke.Assets.Gltf;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Smoke.Assets;

/// <summary>
/// A set of named clips authored on one source skeleton, ready to be retargeted onto a character: what the game reads
/// from a motion pack. It loads either from a GLB (development) or from the cooked <c>.smanim</c> file the build ships.
/// </summary>
/// <remarks>
/// Little-endian layout: a 16-byte
/// header (<c>SMAP</c>, version, flags, raw length, payload length) and a payload, Zstandard-compressed when that is
/// smaller, holding the target-ready flag, skeleton (name, parent, rest TRS, inverse bind and root parent matrices per joint) and the clips
/// (name, then per track: joint, path, interpolation, key times and XYZW values). Loading-time only: it allocates.
/// </remarks>
public sealed class AnimationPack
{
    /// <summary>Extension of the cooked file the build ships in place of the GLB.</summary>
    public const string CookedExtension = MotionPackLocator.CookedExtension;

    private const uint Magic = 0x50414D53; // "SMAP"
    private const ushort Version = 3;
    private const ushort FlagZstandard = 1;
    private const int HeaderSize = 16;

    private readonly string[] _names;
    private readonly AnimationClip[] _clips;
    private string[] _directionOnlyJoints = [];

    public AnimationPack(Skeleton skeleton, ReadOnlySpan<string> names, ReadOnlySpan<AnimationClip> clips)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (names.Length != clips.Length)
            throw new ArgumentException("Every clip needs a name.", nameof(names));
        foreach (var clip in clips)
        {
            ArgumentNullException.ThrowIfNull(clip, nameof(clips));
            if (clip.JointCount != skeleton.JointCount)
                throw new ArgumentException($"Clip '{clip.Name}' does not match the skeleton's {skeleton.JointCount} joints.", nameof(clips));
        }
        Skeleton = skeleton;
        _names = names.ToArray();
        _clips = clips.ToArray();
    }

    /// <summary>The skeleton the clips were authored on.</summary>
    public Skeleton Skeleton { get; }

    public bool TargetReady { get; private init; }

    /// <summary>Offline preparation. A cooked target pack is never retargeted again.</summary>
    public AnimationPack PrepareFor(Skeleton target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (TargetReady)
        {
            RequireTarget(target);
            return this;
        }
        var clips = new AnimationClip[_clips.Length];
        for (var i = 0; i < clips.Length; i++)
            clips[i] = ResolveClip(_clips[i], target);
        return new AnimationPack(target, _names, clips) { TargetReady = true };
    }

    /// <summary>Direct playback for the distributed pack, import on demand for development sources.</summary>
    public AnimationClip ResolveClip(AnimationClip clip, Skeleton target)
    {
        if (!TargetReady)
        {
            var retargeted = HumanoidRetargeter.Retarget(Skeleton, clip, target, directionOnlyJoints: _directionOnlyJoints);
            return clip.Metadata is not null && !ReferenceEquals(retargeted.Metadata, clip.Metadata)
                ? retargeted.WithMetadata(clip.Metadata)
                : retargeted;
        }
        RequireTarget(target);
        if (Array.IndexOf(_clips, clip) < 0)
            throw new ArgumentException("Clip does not belong to this pack.", nameof(clip));
        return clip;
    }

    private void RequireTarget(Skeleton target)
    {
        if (ReferenceEquals(Skeleton, target))
            return;
        if (!Skeleton.Names.SequenceEqual(target.Names) || !Skeleton.Parents.SequenceEqual(target.Parents))
            throw new InvalidDataException("Animation target hierarchy changed. Rebuild the pack.");
        for (var i = 0; i < Skeleton.JointCount; i++)
        {
            var a = Skeleton.RestPose[i];
            var b = target.RestPose[i];
            if (a.Translation != b.Translation || a.Scale != b.Scale ||
                MathF.Min((a.Rotation - b.Rotation).LengthSquared(), (a.Rotation + b.Rotation).LengthSquared()) > 1e-10f ||
                Skeleton.GetRootParentTransform(i) != target.GetRootParentTransform(i))
                throw new InvalidDataException($"Animation target changed at '{Skeleton.Names[i]}'. Rebuild the pack.");
        }
    }

    public ReadOnlySpan<string> Names => _names;
    public ReadOnlySpan<AnimationClip> Clips => _clips;

    /// <summary>The clip named <paramref name="name"/>, or null.</summary>
    public AnimationClip? Find(string name)
    {
        var index = Array.IndexOf(_names, name);
        return index < 0 ? null : _clips[index];
    }

    public bool Contains(string name) => Array.IndexOf(_names, name) >= 0;

    /// <summary>Every animation of a scene, on the skeleton of skin <paramref name="skinIndex"/>.</summary>
    public static AnimationPack FromScene(ImportedScene scene, int skinIndex = 0, HumanoidRigProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var skeleton = scene.CreateSkeleton(skinIndex, profile);
        var animations = scene.Animations.Span;
        var names = new string[animations.Length];
        var clips = new AnimationClip[animations.Length];
        for (var i = 0; i < animations.Length; i++)
        {
            names[i] = animations[i].Name;
            clips[i] = scene.CreateAnimationClip(i, skinIndex);
        }
        return new AnimationPack(skeleton, names, clips);
    }

    /// <summary>Loads a cooked <c>.smanim</c> file, or imports a GLB.</summary>
    public static AnimationPack Load(string path) => Load(path, null);

    public static AnimationPack Load(string path, HumanoidRigProfile? profile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (string.Equals(Path.GetExtension(path), CookedExtension, StringComparison.OrdinalIgnoreCase))
            return Read(File.ReadAllBytes(path), profile);
        var pack = FromScene(GlbMeshImporter.LoadScene(path), profile: profile);
        var directionPath = Path.ChangeExtension(path, ".direction-only.txt");
        if (File.Exists(directionPath))
            pack._directionOnlyJoints = File.ReadAllLines(directionPath);
        var motionSidecar = Path.ChangeExtension(path, ".motion.json");
        if (File.Exists(motionSidecar))
            pack = ApplyMotionSidecar(pack, path, motionSidecar);
        return pack;
    }

    public void Write(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var raw = new MemoryStream();
        using (var writer = new BinaryWriter(raw, Encoding.UTF8, leaveOpen: true))
            WritePayload(writer);
        var rawBytes = raw.GetBuffer().AsSpan(0, (int)raw.Length);

        var flags = (ushort)0;
        var payload = rawBytes;
        byte[]? rented = null;
        try
        {
            var maxLength = checked((int)ZstandardEncoder.GetMaxCompressedLength(rawBytes.Length));
            rented = ArrayPool<byte>.Shared.Rent(maxLength);
            if (ZstandardEncoder.TryCompress(rawBytes, rented, out var written) && written < rawBytes.Length)
            {
                payload = rented.AsSpan(0, written);
                flags = FlagZstandard;
            }

            Span<byte> header = stackalloc byte[HeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], Version);
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], flags);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], rawBytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header[12..], payload.Length);
            output.Write(header);
            output.Write(payload);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public void Save(string path)
    {
        using var file = File.Create(path);
        Write(file);
    }

    public static AnimationPack Read(ReadOnlySpan<byte> file, HumanoidRigProfile? profile = null)
    {
        if (file.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(file) != Magic)
            throw new InvalidDataException("Not a Smoke animation pack.");
        var version = BinaryPrimitives.ReadUInt16LittleEndian(file[4..]);
        if (version != Version)
            throw new InvalidDataException($"Animation pack version {version} is not supported (expected {Version}).");
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(file[6..]);
        var rawLength = BinaryPrimitives.ReadInt32LittleEndian(file[8..]);
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(file[12..]);
        if (rawLength < 0 || payloadLength < 0 || HeaderSize + (long)payloadLength > file.Length)
            throw new InvalidDataException("Animation pack header is corrupt.");
        var payload = file.Slice(HeaderSize, payloadLength);

        byte[] raw;
        if ((flags & FlagZstandard) != 0)
        {
            raw = new byte[rawLength];
            if (!ZstandardDecoder.TryDecompress(payload, raw, out var written) || written != rawLength)
                throw new InvalidDataException("Animation pack Zstandard payload is corrupt.");
        }
        else
        {
            if (payloadLength != rawLength)
                throw new InvalidDataException("Animation pack header is corrupt.");
            raw = payload.ToArray();
        }

        using var reader = new BinaryReader(new MemoryStream(raw, writable: false), Encoding.UTF8);
        try
        {
            return ReadPayload(reader, profile);
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("Animation pack payload is truncated.", exception);
        }
    }

    private void WritePayload(BinaryWriter writer)
    {
        writer.Write(TargetReady);
        writer.Write(_directionOnlyJoints.Length);
        foreach (var joint in _directionOnlyJoints)
            writer.Write(joint);
        var skeleton = Skeleton;
        writer.Write(skeleton.JointCount);
        for (var joint = 0; joint < skeleton.JointCount; joint++)
        {
            writer.Write(skeleton.Names[joint]);
            writer.Write(skeleton.Parents[joint]);
            var rest = skeleton.RestPose[joint];
            WriteVector(writer, rest.Translation);
            WriteVector(writer, new Vector4(rest.Rotation.X, rest.Rotation.Y, rest.Rotation.Z, rest.Rotation.W));
            WriteVector(writer, rest.Scale);
            WriteMatrix(writer, skeleton.InverseBindMatrices[joint]);
            WriteMatrix(writer, skeleton.GetRootParentTransform(joint));
        }

        writer.Write(_clips.Length);
        for (var c = 0; c < _clips.Length; c++)
        {
            var clip = _clips[c];
            writer.Write(_names[c]);
            writer.Write(clip.Tracks.Length);
            foreach (var track in clip.Tracks)
            {
                writer.Write(track.Joint);
                writer.Write((byte)track.Path);
                writer.Write((byte)track.Interpolation);
                writer.Write(track.Times.Length);
                foreach (var time in track.Times)
                    writer.Write(time);
                foreach (var value in track.Values)
                    WriteVector(writer, value);
            }
            var metadata = clip.Metadata;
            writer.Write(metadata is not null);
            if (metadata is not null)
            {
                writer.Write(metadata.IsValidated);
                writer.Write(metadata.StrideDistanceMeters);
                WriteVector(writer, metadata.AverageVelocity);
                var times = metadata.ProgressionTimes;
                var distances = metadata.ProgressionDistances;
                writer.Write(times.Length);
                foreach (var time in times)
                    writer.Write(time);
                foreach (var distance in distances)
                    writer.Write(distance);
                var contacts = metadata.FootContacts;
                writer.Write(contacts.Length);
                foreach (var contact in contacts)
                {
                    writer.Write((byte)contact.Side);
                    writer.Write((byte)contact.Region);
                    writer.Write(contact.StartPhase);
                    writer.Write(contact.EndPhase);
                    writer.Write(contact.Confidence);
                }
            }
        }
    }

    private static AnimationPack ReadPayload(BinaryReader reader, HumanoidRigProfile? profile)
    {
        var targetReady = reader.ReadByte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("Invalid animation target flag.")
        };
        var constraints = reader.ReadInt32();
        if (constraints is < 0 or > Skeleton.MaximumJoints || (targetReady && constraints > 0))
            throw new InvalidDataException("Invalid import constraint count.");
        var directionOnly = new string[constraints];
        for (var i = 0; i < constraints; i++)
            directionOnly[i] = reader.ReadString();
        var jointCount = reader.ReadInt32();
        if (jointCount is <= 0 or > Skeleton.MaximumJoints)
            throw new InvalidDataException($"Animation pack has {jointCount} joints.");
        var names = new string[jointCount];
        var parents = new int[jointCount];
        var rest = new JointTransform[jointCount];
        var inverseBind = new Matrix4x4[jointCount];
        var rootParents = new Matrix4x4[jointCount];
        for (var joint = 0; joint < jointCount; joint++)
        {
            names[joint] = reader.ReadString();
            parents[joint] = reader.ReadInt32();
            var translation = ReadVector3(reader);
            var rotation = ReadVector4(reader);
            var scale = ReadVector3(reader);
            rest[joint] = new JointTransform(translation, new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W), scale);
            inverseBind[joint] = ReadMatrix(reader);
            rootParents[joint] = ReadMatrix(reader);
        }
        var skeleton = new Skeleton(names, parents, rest, inverseBind, rootParents, profile);

        var clipCount = reader.ReadInt32();
        if (clipCount < 0)
            throw new InvalidDataException($"Animation pack has {clipCount} clips.");
        var clipNames = new string[clipCount];
        var clips = new AnimationClip[clipCount];
        for (var c = 0; c < clipCount; c++)
        {
            clipNames[c] = reader.ReadString();
            var trackCount = reader.ReadInt32();
            if (trackCount < 0)
                throw new InvalidDataException($"Clip '{clipNames[c]}' has {trackCount} tracks.");
            var tracks = new AnimationTrack[trackCount];
            for (var t = 0; t < trackCount; t++)
            {
                var joint = reader.ReadInt32();
                var path = (AnimationPath)reader.ReadByte();
                var interpolation = (AnimationInterpolation)reader.ReadByte();
                var keyCount = reader.ReadInt32();
                if (keyCount <= 0)
                    throw new InvalidDataException($"Clip '{clipNames[c]}' has a track with {keyCount} keys.");
                var times = new float[keyCount];
                for (var k = 0; k < keyCount; k++)
                    times[k] = reader.ReadSingle();
                var values = new Vector4[keyCount];
                for (var k = 0; k < keyCount; k++)
                    values[k] = ReadVector4(reader);
                tracks[t] = AnimationTrack.FromNormalizedKeys(joint, path, interpolation, times, values);
            }
            var metadata = ReadClipMetadata(reader, clipNames[c]);
            clips[c] = new AnimationClip(clipNames[c], jointCount, tracks, metadata);
        }
        return new AnimationPack(skeleton, clipNames, clips) { TargetReady = targetReady, _directionOnlyJoints = directionOnly };
    }

    private static ClipMotionMetadata? ReadClipMetadata(BinaryReader reader, string clipName)
    {
        var hasMetadata = reader.ReadByte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException($"Clip '{clipName}' has invalid motion metadata flag.")
        };
        if (!hasMetadata)
            return null;

        var isValidated = reader.ReadByte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException($"Clip '{clipName}' has invalid motion validation flag.")
        };
        var strideDistanceMeters = reader.ReadSingle();
        var averageVelocity = ReadVector3(reader);
        var progressionCount = reader.ReadInt32();
        if (progressionCount is < 0 or > 1_000_000)
            throw new InvalidDataException($"Clip '{clipName}' has {progressionCount} progression samples.");
        var times = new float[progressionCount];
        for (var i = 0; i < progressionCount; i++)
            times[i] = reader.ReadSingle();
        var distances = new float[progressionCount];
        for (var i = 0; i < progressionCount; i++)
            distances[i] = reader.ReadSingle();
        var contactCount = reader.ReadInt32();
        if (contactCount is < 0 or > 10_000)
            throw new InvalidDataException($"Clip '{clipName}' has {contactCount} foot contacts.");
        var contacts = new FootContactInterval[contactCount];
        for (var i = 0; i < contactCount; i++)
        {
            var side = (FootSide)reader.ReadByte();
            var region = (FootContactRegion)reader.ReadByte();
            var startPhase = reader.ReadSingle();
            var endPhase = reader.ReadSingle();
            var confidence = reader.ReadSingle();
            contacts[i] = new FootContactInterval(side, region, startPhase, endPhase, confidence);
        }

        try
        {
            return new ClipMotionMetadata(isValidated, strideDistanceMeters, averageVelocity, times, distances, contacts);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException($"Clip '{clipName}' has invalid motion metadata: {exception.Message}", exception);
        }
    }

    private static AnimationPack ApplyMotionSidecar(AnimationPack pack, string sourcePath, string sidecarPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(sidecarPath));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("version", out var versionProp) ||
            versionProp.GetInt32() != 1 ||
            !root.TryGetProperty("clips", out var clipsProp) ||
            clipsProp.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"Motion sidecar '{sidecarPath}' must have version 1 and a clips object.");
        }

        if (document.RootElement.TryGetProperty("sourceSha256", out var expectedSource))
        {
            using var source = File.OpenRead(sourcePath);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source));
            if (!hash.Equals(expectedSource.GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Motion sidecar '{sidecarPath}' belongs to another source.");
        }
        var updatedClips = pack._clips.ToArray();
        foreach (var entry in clipsProp.EnumerateObject())
        {
            var clipIndex = Array.IndexOf(pack._names, entry.Name);
            if (clipIndex < 0)
                throw new InvalidDataException($"Motion sidecar '{sidecarPath}' references unknown clip '{entry.Name}'.");

            var obj = entry.Value;
            if (obj.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Motion sidecar entry for '{entry.Name}' must be an object.");

            if (!obj.TryGetProperty("validated", out var validatedProp) || validatedProp.ValueKind != JsonValueKind.True)
                throw new InvalidDataException($"Motion sidecar entry for '{entry.Name}' in '{sidecarPath}' is not validated for production use.");

            var stride = obj.TryGetProperty("strideDistanceMeters", out var strideProp) ? strideProp.GetSingle() : 0f;
            var velocity = Vector3.Zero;
            if (obj.TryGetProperty("averageVelocity", out var velProp))
            {
                if (velProp.ValueKind != JsonValueKind.Array || velProp.GetArrayLength() != 3)
                    throw new InvalidDataException($"Motion sidecar '{entry.Name}' averageVelocity must be a 3-element array.");
                velocity = new Vector3(velProp[0].GetSingle(), velProp[1].GetSingle(), velProp[2].GetSingle());
            }

            float[] times = [];
            float[] distances = [];
            if (obj.TryGetProperty("progression", out var progProp))
            {
                if (progProp.ValueKind != JsonValueKind.Object ||
                    !progProp.TryGetProperty("times", out var timesProp) ||
                    !progProp.TryGetProperty("distances", out var distancesProp) ||
                    timesProp.ValueKind != JsonValueKind.Array ||
                    distancesProp.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException($"Motion sidecar '{entry.Name}' progression must contain times and distances arrays.");
                }
                times = ReadFloatArray(timesProp);
                distances = ReadFloatArray(distancesProp);
            }

            FootContactInterval[] contacts = [];
            if (obj.TryGetProperty("footContacts", out var contactsProp))
            {
                if (contactsProp.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"Motion sidecar '{entry.Name}' footContacts must be an array.");
                contacts = new FootContactInterval[contactsProp.GetArrayLength()];
                for (var i = 0; i < contacts.Length; i++)
                {
                    var item = contactsProp[i];
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException($"Motion sidecar '{entry.Name}' footContacts[{i}] must be an object.");
                    if (!Enum.TryParse<FootSide>(item.GetProperty("side").GetString(), ignoreCase: false, out var side))
                        throw new InvalidDataException($"Motion sidecar '{entry.Name}' has invalid foot side.");
                    if (!Enum.TryParse<FootContactRegion>(item.GetProperty("region").GetString(), ignoreCase: false, out var region))
                        throw new InvalidDataException($"Motion sidecar '{entry.Name}' has invalid foot region.");
                    var startPhase = item.GetProperty("startPhase").GetSingle();
                    var endPhase = item.GetProperty("endPhase").GetSingle();
                    var confidence = item.TryGetProperty("confidence", out var confProp) ? confProp.GetSingle() : 1f;
                    contacts[i] = new FootContactInterval(side, region, startPhase, endPhase, confidence);
                }
            }

            try
            {
                var metadata = new ClipMotionMetadata(true, stride, velocity, times, distances, contacts);
                updatedClips[clipIndex] = updatedClips[clipIndex].WithMetadata(metadata);
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"Motion sidecar '{entry.Name}' has invalid values: {exception.Message}", exception);
            }
        }

        return new AnimationPack(pack.Skeleton, pack._names, updatedClips)
        {
            TargetReady = pack.TargetReady,
            _directionOnlyJoints = pack._directionOnlyJoints
        };

        static float[] ReadFloatArray(JsonElement array)
        {
            var result = new float[array.GetArrayLength()];
            for (var i = 0; i < result.Length; i++)
                result[i] = array[i].GetSingle();
            return result;
        }
    }

    private static void WriteVector(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    private static void WriteVector(BinaryWriter writer, Vector4 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
        writer.Write(value.W);
    }

    private static void WriteMatrix(BinaryWriter writer, in Matrix4x4 m)
    {
        for (var row = 0; row < 4; row++)
            for (var column = 0; column < 4; column++)
                writer.Write(m[row, column]);
    }

    private static Vector3 ReadVector3(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static Vector4 ReadVector4(BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static Matrix4x4 ReadMatrix(BinaryReader reader)
    {
        var m = new Matrix4x4();
        for (var row = 0; row < 4; row++)
            for (var column = 0; column < 4; column++)
                m[row, column] = reader.ReadSingle();
        return m;
    }
}
