using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Smoke.Graphics.Abstractions;

/// <summary>Loaded MSDF font metrics paired with its GPU-ready linear SDF/MSDF atlas texture.</summary>
public sealed class MsdfFontAtlas
{
    public MsdfFontAtlas(FontRole role, MsdfFontMetricsTable metrics, RgbaTextureImage atlasImage)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        Role = role;
        Metrics = metrics;
        AtlasImage = atlasImage;
    }

    public FontRole Role { get; }
    public MsdfFontMetricsTable Metrics { get; }
    public RgbaTextureImage AtlasImage { get; }
}

/// <summary>Complete 3-role MSDF typography bundle (TypewriterHeader, FieldReportBody, AnalogTabularNumber).</summary>
public sealed class MsdfFontAtlasSet
{
    /// <summary>Number of atlases a set holds, one per <see cref="FontRole"/>.</summary>
    public const int RoleCount = 4;

    private readonly MsdfFontAtlas[] _atlases = new MsdfFontAtlas[RoleCount];

    public MsdfFontAtlasSet(MsdfFontAtlas header, MsdfFontAtlas body, MsdfFontAtlas tabular, MsdfFontAtlas? icons = null)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(tabular);
        _atlases[(int)FontRole.TypewriterHeader] = header;
        _atlases[(int)FontRole.FieldReportBody] = body;
        _atlases[(int)FontRole.AnalogTabularNumber] = tabular;
        _atlases[(int)FontRole.HudIcon] = icons ?? MsdfFontAtlasLoader.CreateMonospaceFallback(FontRole.HudIcon);
    }

    public MsdfFontAtlas Header => _atlases[(int)FontRole.TypewriterHeader];
    public MsdfFontAtlas Body => _atlases[(int)FontRole.FieldReportBody];
    public MsdfFontAtlas Tabular => _atlases[(int)FontRole.AnalogTabularNumber];
    public MsdfFontAtlas Icons => _atlases[(int)FontRole.HudIcon];

    public MsdfFontAtlas GetAtlas(FontRole role)
    {
        var idx = (int)role;
        return (uint)idx < (uint)_atlases.Length ? _atlases[idx] : _atlases[(int)FontRole.FieldReportBody];
    }

    public MsdfFontMetricsTable GetMetrics(FontRole role) => GetAtlas(role).Metrics;

    public static MsdfFontAtlasSet CreateMonospaceFallback() =>
        MsdfFontAtlasLoader.CreateMonospaceFallbackSet();
}

public sealed record MsdfAtlasJsonDocument(
    MsdfAtlasHeaderJson? Atlas,
    MsdfGlyphJson[]? Glyphs);

public sealed record MsdfAtlasHeaderJson(
    string? Type,
    float DistanceRange,
    float Size,
    int Width,
    int Height,
    string? YOrigin);

public sealed record MsdfGlyphJson(
    int Unicode,
    float Advance,
    MsdfBoundsJson? PlaneBounds,
    MsdfBoundsJson? AtlasBounds);

public sealed record MsdfBoundsJson(
    float Left,
    float Bottom,
    float Right,
    float Top);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MsdfAtlasJsonDocument))]
[JsonSerializable(typeof(MsdfAtlasHeaderJson))]
[JsonSerializable(typeof(MsdfGlyphJson))]
[JsonSerializable(typeof(MsdfBoundsJson))]
internal sealed partial class MsdfMetricsJsonContext : JsonSerializerContext;

/// <summary>
/// Native AOT-safe (zero-reflection) MSDF font metrics and atlas loader supporting binary (.msdf.bin),
/// source-generated JSON (<c>msdf-atlas-gen</c> format), and procedural embedded SDF fallbacks.
/// </summary>
public static class MsdfFontAtlasLoader
{
    public const uint BinaryMagic = 0x4644534Du; // "MSDF" little-endian
    public const ushort BinaryVersion = 1;
    public const int FallbackAtlasSize = 512;
    public const int FallbackGridCells = 16;
    public const float FallbackPixelRange = 4f;

    public static string GetFontSlug(FontRole role) => role switch
    {
        FontRole.TypewriterHeader => "oswald",
        FontRole.FieldReportBody => "ibm-plex-sans",
        FontRole.AnalogTabularNumber => "ibm-plex-mono",
        FontRole.HudIcon => "hud-icons",
        _ => "ibm-plex-sans"
    };

    public static MsdfFontAtlas CreateMonospaceFallback(FontRole role = FontRole.FieldReportBody)
    {
        var advanceEm = role switch
        {
            FontRole.TypewriterHeader => 0.62f,
            FontRole.FieldReportBody => 0.60f,
            FontRole.AnalogTabularNumber => 0.60f,
            _ => 0.60f
        };
        var metrics = MsdfFontMetricsTable.CreateMonospaceFallback(advanceEm, FallbackPixelRange);
        var image = GenerateProceduralSdfAtlas(role);
        return new MsdfFontAtlas(role, metrics, image);
    }

    public static MsdfFontAtlasSet CreateMonospaceFallbackSet() => new(
        CreateMonospaceFallback(FontRole.TypewriterHeader),
        CreateMonospaceFallback(FontRole.FieldReportBody),
        CreateMonospaceFallback(FontRole.AnalogTabularNumber),
        CreateMonospaceFallback(FontRole.HudIcon));

    public static MsdfFontAtlasSet LoadFontSet(
        string? fontsDirectory,
        Func<ReadOnlySpan<byte>, RgbaTextureImage>? pngDecoder = null,
        JsonTypeInfo<MsdfAtlasJsonDocument>? jsonTypeInfo = null) =>
        new(
            LoadRoleAtlas(FontRole.TypewriterHeader, fontsDirectory, pngDecoder, jsonTypeInfo),
            LoadRoleAtlas(FontRole.FieldReportBody, fontsDirectory, pngDecoder, jsonTypeInfo),
            LoadRoleAtlas(FontRole.AnalogTabularNumber, fontsDirectory, pngDecoder, jsonTypeInfo),
            LoadRoleAtlas(FontRole.HudIcon, fontsDirectory, pngDecoder, jsonTypeInfo));

    public static MsdfFontAtlas LoadRoleAtlas(
        FontRole role,
        string? fontsDirectory,
        Func<ReadOnlySpan<byte>, RgbaTextureImage>? pngDecoder = null,
        JsonTypeInfo<MsdfAtlasJsonDocument>? jsonTypeInfo = null)
    {
        if (!string.IsNullOrWhiteSpace(fontsDirectory) && Directory.Exists(fontsDirectory) && pngDecoder is not null)
        {
            var slug = GetFontSlug(role);
            var pngPath = Path.Combine(fontsDirectory, slug + ".png");
            if (File.Exists(pngPath))
            {
                var binPath = Path.Combine(fontsDirectory, slug + ".msdf.bin");
                var jsonPath = Path.Combine(fontsDirectory, slug + ".json");
                MsdfFontMetricsTable? metrics = null;

                if (File.Exists(binPath))
                    metrics = ParseBinaryMetrics(File.ReadAllBytes(binPath));
                else if (File.Exists(jsonPath))
                    metrics = ParseJsonMetrics(File.ReadAllBytes(jsonPath), jsonTypeInfo);

                if (metrics is not null)
                {
                    var atlasImage = pngDecoder(File.ReadAllBytes(pngPath));
                    if (atlasImage.ColorSpace != TextureColorSpace.Linear)
                        atlasImage = atlasImage with { ColorSpace = TextureColorSpace.Linear };
                    return new MsdfFontAtlas(role, metrics, atlasImage);
                }
            }
        }

        return CreateMonospaceFallback(role);
    }

    public static MsdfFontMetricsTable ParseJsonMetrics(
        string json,
        JsonTypeInfo<MsdfAtlasJsonDocument>? jsonTypeInfo = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var doc = JsonSerializer.Deserialize(json, jsonTypeInfo ?? MsdfMetricsJsonContext.Default.MsdfAtlasJsonDocument)
            ?? throw new InvalidDataException("MSDF metrics JSON deserialized to null.");
        return BuildMetricsFromDocument(doc);
    }

    public static MsdfFontMetricsTable ParseJsonMetrics(
        ReadOnlySpan<byte> utf8Json,
        JsonTypeInfo<MsdfAtlasJsonDocument>? jsonTypeInfo = null)
    {
        var doc = JsonSerializer.Deserialize(utf8Json, jsonTypeInfo ?? MsdfMetricsJsonContext.Default.MsdfAtlasJsonDocument)
            ?? throw new InvalidDataException("MSDF metrics JSON deserialized to null.");
        return BuildMetricsFromDocument(doc);
    }

    public static void WriteBinaryMetrics(
        MsdfFontMetricsTable metrics,
        int atlasWidth,
        int atlasHeight,
        Stream destination)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(atlasWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(atlasHeight);

        var count = 0;
        for (var cp = 0; cp < MsdfFontMetricsTable.CodepointTableSize; cp++)
        {
            var glyph = metrics.GetGlyph((char)cp);
            if (glyph.IsValid)
                count++;
        }

        Span<byte> header = stackalloc byte[18];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], BinaryMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..6], BinaryVersion);
        BinaryPrimitives.WriteSingleLittleEndian(header[6..10], metrics.PixelRange);
        BinaryPrimitives.WriteInt32LittleEndian(header[10..14], atlasWidth);
        BinaryPrimitives.WriteInt32LittleEndian(header[14..18], atlasHeight);
        destination.Write(header);

        Span<byte> countBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(countBytes, (ushort)count);
        destination.Write(countBytes);

        Span<byte> record = stackalloc byte[38];
        for (var cp = 0; cp < MsdfFontMetricsTable.CodepointTableSize; cp++)
        {
            var glyph = metrics.GetGlyph((char)cp);
            if (!glyph.IsValid)
                continue;

            BinaryPrimitives.WriteUInt16LittleEndian(record[0..2], (ushort)cp);
            BinaryPrimitives.WriteSingleLittleEndian(record[2..6], glyph.AdvanceEm);
            BinaryPrimitives.WriteSingleLittleEndian(record[6..10], glyph.PlaneMinX);
            BinaryPrimitives.WriteSingleLittleEndian(record[10..14], glyph.PlaneMinY);
            BinaryPrimitives.WriteSingleLittleEndian(record[14..18], glyph.PlaneMaxX);
            BinaryPrimitives.WriteSingleLittleEndian(record[18..22], glyph.PlaneMaxY);
            BinaryPrimitives.WriteSingleLittleEndian(record[22..26], glyph.UvMinX);
            BinaryPrimitives.WriteSingleLittleEndian(record[26..30], glyph.UvMinY);
            BinaryPrimitives.WriteSingleLittleEndian(record[30..34], glyph.UvMaxX);
            BinaryPrimitives.WriteSingleLittleEndian(record[34..38], glyph.UvMaxY);
            destination.Write(record);
        }
    }

    public static MsdfFontMetricsTable ParseBinaryMetrics(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20)
            throw new InvalidDataException("Binary MSDF metrics buffer is truncated.");

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        if (magic != BinaryMagic)
            throw new InvalidDataException($"Invalid MSDF binary magic: 0x{magic:X8}.");

        var version = BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]);
        if (version != BinaryVersion)
            throw new NotSupportedException($"Unsupported MSDF binary metrics version {version}.");

        var pixelRange = BinaryPrimitives.ReadSingleLittleEndian(data[6..10]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data[18..20]);
        var expectedBytes = 20 + count * 38;
        if (data.Length < expectedBytes)
            throw new InvalidDataException("Binary MSDF metrics buffer ended before all glyph records.");

        var table = new MsdfFontMetricsTable(pixelRange > 0f ? pixelRange : FallbackPixelRange);
        var offset = 20;
        for (var i = 0; i < count; i++)
        {
            var rec = data.Slice(offset, 38);
            var cp = BinaryPrimitives.ReadUInt16LittleEndian(rec[0..2]);
            var metrics = new MsdfGlyphMetrics(
                advanceEm: BinaryPrimitives.ReadSingleLittleEndian(rec[2..6]),
                planeMinX: BinaryPrimitives.ReadSingleLittleEndian(rec[6..10]),
                planeMinY: BinaryPrimitives.ReadSingleLittleEndian(rec[10..14]),
                planeMaxX: BinaryPrimitives.ReadSingleLittleEndian(rec[14..18]),
                planeMaxY: BinaryPrimitives.ReadSingleLittleEndian(rec[18..22]),
                uvMinX: BinaryPrimitives.ReadSingleLittleEndian(rec[22..26]),
                uvMinY: BinaryPrimitives.ReadSingleLittleEndian(rec[26..30]),
                uvMaxX: BinaryPrimitives.ReadSingleLittleEndian(rec[30..34]),
                uvMaxY: BinaryPrimitives.ReadSingleLittleEndian(rec[34..38]));

            if (cp < MsdfFontMetricsTable.CodepointTableSize)
                table.SetGlyph((char)cp, in metrics);

            offset += 38;
        }

        return table;
    }

    private static MsdfFontMetricsTable BuildMetricsFromDocument(MsdfAtlasJsonDocument doc)
    {
        var atlas = doc.Atlas ?? throw new InvalidDataException("MSDF JSON is missing 'atlas' metadata.");
        if (atlas.Width <= 0 || atlas.Height <= 0)
            throw new InvalidDataException("MSDF JSON atlas dimensions must be positive.");

        var pixelRange = atlas.DistanceRange > 0f ? atlas.DistanceRange : FallbackPixelRange;
        var yTopDown = string.Equals(atlas.YOrigin, "top", StringComparison.OrdinalIgnoreCase);
        var invW = 1f / atlas.Width;
        var invH = 1f / atlas.Height;
        var table = new MsdfFontMetricsTable(pixelRange);

        if (doc.Glyphs is null)
            return table;

        foreach (var g in doc.Glyphs)
        {
            if (g.Unicode is < 0 or >= MsdfFontMetricsTable.CodepointTableSize)
                continue;

            var plane = g.PlaneBounds;
            var atlasBounds = g.AtlasBounds;
            if (plane is null || atlasBounds is null)
            {
                table.SetGlyph((char)g.Unicode, new MsdfGlyphMetrics(g.Advance, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f));
                continue;
            }

            var uvMinX = atlasBounds.Left * invW;
            var uvMaxX = atlasBounds.Right * invW;
            var uvMinY = yTopDown ? atlasBounds.Top * invH : 1f - atlasBounds.Top * invH;
            var uvMaxY = yTopDown ? atlasBounds.Bottom * invH : 1f - atlasBounds.Bottom * invH;

            table.SetGlyph((char)g.Unicode, new MsdfGlyphMetrics(
                g.Advance,
                plane.Left,
                plane.Bottom,
                plane.Right,
                plane.Top,
                uvMinX,
                uvMinY,
                uvMaxX,
                uvMaxY));
        }

        return table;
    }

    private readonly record struct StrokeSegment(float X0, float Y0, float X1, float Y1);

    private static RgbaTextureImage GenerateProceduralSdfAtlas(FontRole role)
    {
        const int size = FallbackAtlasSize;
        const int cellSize = size / FallbackGridCells; // 32 px
        const float pad = 4.5f;
        const float activeW = cellSize - pad * 2f;
        const float activeH = cellSize - pad * 2f;

        var strokeRadiusTexels = role switch
        {
            FontRole.TypewriterHeader => 2.50f,
            FontRole.AnalogTabularNumber => 2.25f,
            _ => 2.05f
        };

        var pixels = new byte[size * size * 4];
        Span<StrokeSegment> segments = stackalloc StrokeSegment[24];

        for (var code = 0; code < MsdfFontMetricsTable.CodepointTableSize; code++)
        {
            var col = code % FallbackGridCells;
            var row = code / FallbackGridCells;
            var cellOriginX = col * cellSize;
            var cellOriginY = row * cellSize;

            var segCount = GetGlyphStrokes((char)code, segments);
            for (var py = 0; py < cellSize; py++)
            {
                var destY = cellOriginY + py;
                var rowBase = destY * size * 4;
                var ny = (py + 0.5f - pad) / activeH;

                for (var px = 0; px < cellSize; px++)
                {
                    var distTexels = float.PositiveInfinity;
                    if (segCount > 0)
                    {
                        var nx = (px + 0.5f - pad) / activeW;
                        for (var s = 0; s < segCount; s++)
                        {
                            var seg = segments[s];
                            var d = DistanceToSegmentTexels(nx, ny, seg.X0, seg.Y0, seg.X1, seg.Y1, activeW, activeH);
                            if (d < distTexels)
                                distTexels = d;
                        }
                    }

                    // Positive inside stroke, negative outside; encode matching msdfgen pxrange=4 convention.
                    var insideDistTexels = segCount > 0 ? strokeRadiusTexels - distTexels : -FallbackPixelRange;
                    var encoded = Math.Clamp(0.5f + insideDistTexels / FallbackPixelRange, 0f, 1f);
                    var byteVal = (byte)MathF.Round(encoded * 255f);

                    var idx = rowBase + (cellOriginX + px) * 4;
                    pixels[idx] = byteVal;
                    pixels[idx + 1] = byteVal;
                    pixels[idx + 2] = byteVal;
                    pixels[idx + 3] = 255;
                }
            }
        }

        return new RgbaTextureImage(size, size, pixels, TextureColorSpace.Linear)
        {
            PixelFormat = TexturePixelFormat.Rgba8,
            MipCount = 1
        };
    }

    private static float DistanceToSegmentTexels(
        float px, float py,
        float x0, float y0,
        float x1, float y1,
        float scaleX, float scaleY)
    {
        var ax = (px - x0) * scaleX;
        var ay = (py - y0) * scaleY;
        var bx = (x1 - x0) * scaleX;
        var by = (y1 - y0) * scaleY;
        var lenSq = bx * bx + by * by;
        if (lenSq < 1e-6f)
            return MathF.Sqrt(ax * ax + ay * ay);

        var t = Math.Clamp((ax * bx + ay * by) / lenSq, 0f, 1f);
        var dx = ax - bx * t;
        var dy = ay - by * t;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static void AddSeg(Span<StrokeSegment> dst, ref int count, float x0, float y0, float x1, float y1)
    {
        if (count < dst.Length)
            dst[count++] = new StrokeSegment(x0, y0, x1, y1);
    }

    private static int GetGlyphStrokes(char ch, Span<StrokeSegment> dst)
    {
        if (ch is ' ' or '\u00A0' or < (char)32)
            return 0;

        var count = 0;

        // Split diacritics and base character cleanly so PT-BR accented letters share consistent legibility.
        var baseChar = StripDiacritic(ch, out var accentKind);
        var isLower = baseChar is >= 'a' and <= 'z';
        var upper = isLower ? (char)(baseChar - 32) : baseChar;

        if (accentKind != AccentKind.None)
        {
            var topY = isLower ? 0.16f : 0.03f;
            var accentBaseY = isLower ? 0.25f : 0.12f;
            switch (accentKind)
            {
                case AccentKind.Acute:
                    AddSeg(dst, ref count, 0.45f, accentBaseY, 0.62f, topY);
                    break;
                case AccentKind.Grave:
                    AddSeg(dst, ref count, 0.38f, topY, 0.55f, accentBaseY);
                    break;
                case AccentKind.Circumflex:
                    AddSeg(dst, ref count, 0.32f, accentBaseY, 0.50f, topY);
                    AddSeg(dst, ref count, 0.50f, topY, 0.68f, accentBaseY);
                    break;
                case AccentKind.Tilde:
                    AddSeg(dst, ref count, 0.28f, accentBaseY, 0.42f, topY);
                    AddSeg(dst, ref count, 0.42f, topY, 0.58f, accentBaseY);
                    AddSeg(dst, ref count, 0.58f, accentBaseY, 0.72f, topY);
                    break;
                case AccentKind.Diaeresis:
                    AddSeg(dst, ref count, 0.35f, topY + 0.03f, 0.35f, topY + 0.05f);
                    AddSeg(dst, ref count, 0.65f, topY + 0.03f, 0.65f, topY + 0.05f);
                    break;
                case AccentKind.Cedilla:
                    AddSeg(dst, ref count, 0.50f, 0.88f, 0.54f, 0.94f);
                    AddSeg(dst, ref count, 0.54f, 0.94f, 0.42f, 0.99f);
                    break;
            }
        }

        // Shift body slightly down when an uppercase letter carries a top diacritic.
        var bodyTop = accentKind is not (AccentKind.None or AccentKind.Cedilla)
            ? (isLower ? 0.34f : 0.22f)
            : (isLower ? 0.30f : 0.10f);
        var bodyBot = 0.88f;
        var midY = (bodyTop + bodyBot) * 0.5f;

        if (isLower)
        {
            AppendLowerGlyph(dst, ref count, upper, bodyTop, bodyBot, midY);
            return count;
        }

        switch (upper)
        {
            case 'A':
                AddSeg(dst, ref count, 0.15f, bodyBot, 0.50f, bodyTop);
                AddSeg(dst, ref count, 0.50f, bodyTop, 0.85f, bodyBot);
                AddSeg(dst, ref count, 0.26f, midY + 0.07f, 0.74f, midY + 0.07f);
                break;
            case 'B':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.65f, bodyTop);
                AddSeg(dst, ref count, 0.65f, bodyTop, 0.78f, bodyTop + 0.10f);
                AddSeg(dst, ref count, 0.78f, bodyTop + 0.10f, 0.78f, midY - 0.06f);
                AddSeg(dst, ref count, 0.78f, midY - 0.06f, 0.65f, midY);
                AddSeg(dst, ref count, 0.20f, midY, 0.70f, midY);
                AddSeg(dst, ref count, 0.70f, midY, 0.82f, midY + 0.08f);
                AddSeg(dst, ref count, 0.82f, midY + 0.08f, 0.82f, bodyBot - 0.10f);
                AddSeg(dst, ref count, 0.82f, bodyBot - 0.10f, 0.68f, bodyBot);
                AddSeg(dst, ref count, 0.68f, bodyBot, 0.20f, bodyBot);
                break;
            case 'C':
                AddSeg(dst, ref count, 0.80f, bodyTop + 0.10f, 0.62f, bodyTop);
                AddSeg(dst, ref count, 0.62f, bodyTop, 0.34f, bodyTop);
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.18f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyTop + 0.16f, 0.18f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyBot - 0.16f, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.62f, bodyBot);
                AddSeg(dst, ref count, 0.62f, bodyBot, 0.80f, bodyBot - 0.10f);
                break;
            case 'D':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.60f, bodyTop);
                AddSeg(dst, ref count, 0.60f, bodyTop, 0.82f, bodyTop + 0.18f);
                AddSeg(dst, ref count, 0.82f, bodyTop + 0.18f, 0.82f, bodyBot - 0.18f);
                AddSeg(dst, ref count, 0.82f, bodyBot - 0.18f, 0.60f, bodyBot);
                AddSeg(dst, ref count, 0.60f, bodyBot, 0.20f, bodyBot);
                break;
            case 'E':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.80f, bodyTop);
                AddSeg(dst, ref count, 0.20f, midY, 0.68f, midY);
                AddSeg(dst, ref count, 0.20f, bodyBot, 0.80f, bodyBot);
                break;
            case 'F':
                AddSeg(dst, ref count, 0.22f, bodyTop, 0.22f, bodyBot);
                AddSeg(dst, ref count, 0.22f, bodyTop, 0.80f, bodyTop);
                AddSeg(dst, ref count, 0.22f, midY, 0.68f, midY);
                break;
            case 'G':
                AddSeg(dst, ref count, 0.80f, bodyTop + 0.10f, 0.62f, bodyTop);
                AddSeg(dst, ref count, 0.62f, bodyTop, 0.34f, bodyTop);
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.18f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyTop + 0.16f, 0.18f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyBot - 0.16f, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.78f, bodyBot);
                AddSeg(dst, ref count, 0.78f, bodyBot, 0.78f, midY + 0.04f);
                AddSeg(dst, ref count, 0.78f, midY + 0.04f, 0.52f, midY + 0.04f);
                break;
            case 'H':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.80f, bodyTop, 0.80f, bodyBot);
                AddSeg(dst, ref count, 0.20f, midY, 0.80f, midY);
                break;
            case 'I':
                AddSeg(dst, ref count, 0.30f, bodyTop, 0.70f, bodyTop);
                AddSeg(dst, ref count, 0.50f, bodyTop, 0.50f, bodyBot);
                AddSeg(dst, ref count, 0.30f, bodyBot, 0.70f, bodyBot);
                break;
            case 'J':
                AddSeg(dst, ref count, 0.72f, bodyTop, 0.72f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.72f, bodyBot - 0.16f, 0.56f, bodyBot);
                AddSeg(dst, ref count, 0.56f, bodyBot, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.20f, bodyBot - 0.14f);
                break;
            case 'K':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.78f, bodyTop, 0.20f, midY + 0.04f);
                AddSeg(dst, ref count, 0.32f, midY - 0.02f, 0.82f, bodyBot);
                break;
            case 'L':
                AddSeg(dst, ref count, 0.22f, bodyTop, 0.22f, bodyBot);
                AddSeg(dst, ref count, 0.22f, bodyBot, 0.80f, bodyBot);
                break;
            case 'M':
                AddSeg(dst, ref count, 0.16f, bodyBot, 0.16f, bodyTop);
                AddSeg(dst, ref count, 0.16f, bodyTop, 0.50f, midY + 0.05f);
                AddSeg(dst, ref count, 0.50f, midY + 0.05f, 0.84f, bodyTop);
                AddSeg(dst, ref count, 0.84f, bodyTop, 0.84f, bodyBot);
                break;
            case 'N':
                AddSeg(dst, ref count, 0.20f, bodyBot, 0.20f, bodyTop);
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.80f, bodyBot);
                AddSeg(dst, ref count, 0.80f, bodyBot, 0.80f, bodyTop);
                break;
            case 'O':
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.66f, bodyTop);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.82f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.82f, bodyTop + 0.16f, 0.82f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.82f, bodyBot - 0.16f, 0.66f, bodyBot);
                AddSeg(dst, ref count, 0.66f, bodyBot, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.18f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyBot - 0.16f, 0.18f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyTop + 0.16f, 0.34f, bodyTop);
                break;
            case 'P':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.66f, bodyTop);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.80f, bodyTop + 0.10f);
                AddSeg(dst, ref count, 0.80f, bodyTop + 0.10f, 0.80f, midY - 0.05f);
                AddSeg(dst, ref count, 0.80f, midY - 0.05f, 0.66f, midY + 0.04f);
                AddSeg(dst, ref count, 0.66f, midY + 0.04f, 0.20f, midY + 0.04f);
                break;
            case 'Q':
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.66f, bodyTop);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.82f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.82f, bodyTop + 0.16f, 0.82f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.82f, bodyBot - 0.16f, 0.66f, bodyBot);
                AddSeg(dst, ref count, 0.66f, bodyBot, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.18f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyBot - 0.16f, 0.18f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.18f, bodyTop + 0.16f, 0.34f, bodyTop);
                AddSeg(dst, ref count, 0.56f, bodyBot - 0.16f, 0.86f, bodyBot + 0.06f);
                break;
            case 'R':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.66f, bodyTop);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.80f, bodyTop + 0.10f);
                AddSeg(dst, ref count, 0.80f, bodyTop + 0.10f, 0.80f, midY - 0.04f);
                AddSeg(dst, ref count, 0.80f, midY - 0.04f, 0.66f, midY + 0.04f);
                AddSeg(dst, ref count, 0.66f, midY + 0.04f, 0.20f, midY + 0.04f);
                AddSeg(dst, ref count, 0.54f, midY + 0.04f, 0.82f, bodyBot);
                break;
            case 'S':
                AddSeg(dst, ref count, 0.76f, bodyTop + 0.08f, 0.60f, bodyTop);
                AddSeg(dst, ref count, 0.60f, bodyTop, 0.34f, bodyTop);
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.20f, bodyTop + 0.10f);
                AddSeg(dst, ref count, 0.20f, bodyTop + 0.10f, 0.20f, midY - 0.06f);
                AddSeg(dst, ref count, 0.20f, midY - 0.06f, 0.78f, midY + 0.06f);
                AddSeg(dst, ref count, 0.78f, midY + 0.06f, 0.78f, bodyBot - 0.10f);
                AddSeg(dst, ref count, 0.78f, bodyBot - 0.10f, 0.64f, bodyBot);
                AddSeg(dst, ref count, 0.64f, bodyBot, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.18f, bodyBot - 0.08f);
                break;
            case 'T':
                AddSeg(dst, ref count, 0.14f, bodyTop, 0.86f, bodyTop);
                AddSeg(dst, ref count, 0.50f, bodyTop, 0.50f, bodyBot);
                break;
            case 'U':
                AddSeg(dst, ref count, 0.20f, bodyTop, 0.20f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.20f, bodyBot - 0.16f, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.66f, bodyBot);
                AddSeg(dst, ref count, 0.66f, bodyBot, 0.80f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.80f, bodyBot - 0.16f, 0.80f, bodyTop);
                break;
            case 'V':
                AddSeg(dst, ref count, 0.16f, bodyTop, 0.50f, bodyBot);
                AddSeg(dst, ref count, 0.50f, bodyBot, 0.84f, bodyTop);
                break;
            case 'W':
                AddSeg(dst, ref count, 0.12f, bodyTop, 0.30f, bodyBot);
                AddSeg(dst, ref count, 0.30f, bodyBot, 0.50f, midY);
                AddSeg(dst, ref count, 0.50f, midY, 0.70f, bodyBot);
                AddSeg(dst, ref count, 0.70f, bodyBot, 0.88f, bodyTop);
                break;
            case 'X':
                AddSeg(dst, ref count, 0.18f, bodyTop, 0.82f, bodyBot);
                AddSeg(dst, ref count, 0.82f, bodyTop, 0.18f, bodyBot);
                break;
            case 'Y':
                AddSeg(dst, ref count, 0.18f, bodyTop, 0.50f, midY + 0.02f);
                AddSeg(dst, ref count, 0.82f, bodyTop, 0.50f, midY + 0.02f);
                AddSeg(dst, ref count, 0.50f, midY + 0.02f, 0.50f, bodyBot);
                break;
            case 'Z':
                AddSeg(dst, ref count, 0.18f, bodyTop, 0.82f, bodyTop);
                AddSeg(dst, ref count, 0.82f, bodyTop, 0.18f, bodyBot);
                AddSeg(dst, ref count, 0.18f, bodyBot, 0.82f, bodyBot);
                break;
            case '0':
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.66f, bodyTop);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.80f, bodyTop + 0.14f);
                AddSeg(dst, ref count, 0.80f, bodyTop + 0.14f, 0.80f, bodyBot - 0.14f);
                AddSeg(dst, ref count, 0.80f, bodyBot - 0.14f, 0.66f, bodyBot);
                AddSeg(dst, ref count, 0.66f, bodyBot, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.20f, bodyBot - 0.14f);
                AddSeg(dst, ref count, 0.20f, bodyBot - 0.14f, 0.20f, bodyTop + 0.14f);
                AddSeg(dst, ref count, 0.20f, bodyTop + 0.14f, 0.34f, bodyTop);
                AddSeg(dst, ref count, 0.26f, bodyBot - 0.16f, 0.74f, bodyTop + 0.16f);
                break;
            case '1':
                AddSeg(dst, ref count, 0.30f, bodyTop + 0.14f, 0.52f, bodyTop);
                AddSeg(dst, ref count, 0.52f, bodyTop, 0.52f, bodyBot);
                AddSeg(dst, ref count, 0.26f, bodyBot, 0.76f, bodyBot);
                break;
            case '2':
                AddSeg(dst, ref count, 0.22f, bodyTop + 0.14f, 0.36f, bodyTop);
                AddSeg(dst, ref count, 0.36f, bodyTop, 0.66f, bodyTop);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.80f, bodyTop + 0.14f);
                AddSeg(dst, ref count, 0.80f, bodyTop + 0.14f, 0.80f, midY - 0.06f);
                AddSeg(dst, ref count, 0.80f, midY - 0.06f, 0.20f, bodyBot);
                AddSeg(dst, ref count, 0.20f, bodyBot, 0.82f, bodyBot);
                break;
            case '3':
                AddSeg(dst, ref count, 0.22f, bodyTop + 0.08f, 0.38f, bodyTop);
                AddSeg(dst, ref count, 0.38f, bodyTop, 0.68f, bodyTop);
                AddSeg(dst, ref count, 0.68f, bodyTop, 0.80f, bodyTop + 0.12f);
                AddSeg(dst, ref count, 0.80f, bodyTop + 0.12f, 0.80f, midY - 0.04f);
                AddSeg(dst, ref count, 0.80f, midY - 0.04f, 0.44f, midY);
                AddSeg(dst, ref count, 0.80f, midY + 0.04f, 0.80f, bodyBot - 0.12f);
                AddSeg(dst, ref count, 0.80f, bodyBot - 0.12f, 0.68f, bodyBot);
                AddSeg(dst, ref count, 0.68f, bodyBot, 0.36f, bodyBot);
                AddSeg(dst, ref count, 0.36f, bodyBot, 0.20f, bodyBot - 0.08f);
                break;
            case '4':
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.18f, midY + 0.12f);
                AddSeg(dst, ref count, 0.18f, midY + 0.12f, 0.84f, midY + 0.12f);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.66f, bodyBot);
                break;
            case '5':
                AddSeg(dst, ref count, 0.78f, bodyTop, 0.24f, bodyTop);
                AddSeg(dst, ref count, 0.24f, bodyTop, 0.22f, midY - 0.04f);
                AddSeg(dst, ref count, 0.22f, midY - 0.04f, 0.66f, midY - 0.04f);
                AddSeg(dst, ref count, 0.66f, midY - 0.04f, 0.80f, midY + 0.08f);
                AddSeg(dst, ref count, 0.80f, midY + 0.08f, 0.80f, bodyBot - 0.12f);
                AddSeg(dst, ref count, 0.80f, bodyBot - 0.12f, 0.66f, bodyBot);
                AddSeg(dst, ref count, 0.66f, bodyBot, 0.32f, bodyBot);
                AddSeg(dst, ref count, 0.32f, bodyBot, 0.20f, bodyBot - 0.08f);
                break;
            case '6':
                AddSeg(dst, ref count, 0.72f, bodyTop + 0.04f, 0.42f, bodyTop);
                AddSeg(dst, ref count, 0.42f, bodyTop, 0.22f, bodyTop + 0.18f);
                AddSeg(dst, ref count, 0.22f, bodyTop + 0.18f, 0.22f, bodyBot - 0.14f);
                AddSeg(dst, ref count, 0.22f, bodyBot - 0.14f, 0.36f, bodyBot);
                AddSeg(dst, ref count, 0.36f, bodyBot, 0.68f, bodyBot);
                AddSeg(dst, ref count, 0.68f, bodyBot, 0.80f, bodyBot - 0.14f);
                AddSeg(dst, ref count, 0.80f, bodyBot - 0.14f, 0.80f, midY + 0.04f);
                AddSeg(dst, ref count, 0.80f, midY + 0.04f, 0.66f, midY - 0.04f);
                AddSeg(dst, ref count, 0.66f, midY - 0.04f, 0.22f, midY - 0.04f);
                break;
            case '7':
                AddSeg(dst, ref count, 0.18f, bodyTop, 0.82f, bodyTop);
                AddSeg(dst, ref count, 0.82f, bodyTop, 0.38f, bodyBot);
                break;
            case '8':
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.66f, bodyTop);
                AddSeg(dst, ref count, 0.66f, bodyTop, 0.78f, bodyTop + 0.10f);
                AddSeg(dst, ref count, 0.78f, bodyTop + 0.10f, 0.78f, midY - 0.06f);
                AddSeg(dst, ref count, 0.78f, midY - 0.06f, 0.22f, midY + 0.06f);
                AddSeg(dst, ref count, 0.22f, midY + 0.06f, 0.22f, bodyBot - 0.10f);
                AddSeg(dst, ref count, 0.22f, bodyBot - 0.10f, 0.34f, bodyBot);
                AddSeg(dst, ref count, 0.34f, bodyBot, 0.66f, bodyBot);
                AddSeg(dst, ref count, 0.66f, bodyBot, 0.78f, bodyBot - 0.10f);
                AddSeg(dst, ref count, 0.78f, bodyBot - 0.10f, 0.78f, midY + 0.06f);
                AddSeg(dst, ref count, 0.78f, midY + 0.06f, 0.22f, midY - 0.06f);
                AddSeg(dst, ref count, 0.22f, midY - 0.06f, 0.22f, bodyTop + 0.10f);
                AddSeg(dst, ref count, 0.22f, bodyTop + 0.10f, 0.34f, bodyTop);
                break;
            case '9':
                AddSeg(dst, ref count, 0.28f, bodyBot - 0.04f, 0.58f, bodyBot);
                AddSeg(dst, ref count, 0.58f, bodyBot, 0.78f, bodyBot - 0.18f);
                AddSeg(dst, ref count, 0.78f, bodyBot - 0.18f, 0.78f, bodyTop + 0.14f);
                AddSeg(dst, ref count, 0.78f, bodyTop + 0.14f, 0.64f, bodyTop);
                AddSeg(dst, ref count, 0.64f, bodyTop, 0.34f, bodyTop);
                AddSeg(dst, ref count, 0.34f, bodyTop, 0.22f, bodyTop + 0.14f);
                AddSeg(dst, ref count, 0.22f, bodyTop + 0.14f, 0.22f, midY - 0.02f);
                AddSeg(dst, ref count, 0.22f, midY - 0.02f, 0.36f, midY + 0.06f);
                AddSeg(dst, ref count, 0.36f, midY + 0.06f, 0.78f, midY + 0.06f);
                break;
            case '.':
                AddSeg(dst, ref count, 0.50f, bodyBot - 0.03f, 0.50f, bodyBot);
                break;
            case ',':
                AddSeg(dst, ref count, 0.52f, bodyBot - 0.06f, 0.44f, bodyBot + 0.08f);
                break;
            case ':':
                AddSeg(dst, ref count, 0.50f, midY - 0.10f, 0.50f, midY - 0.08f);
                AddSeg(dst, ref count, 0.50f, bodyBot - 0.03f, 0.50f, bodyBot);
                break;
            case ';':
                AddSeg(dst, ref count, 0.50f, midY - 0.10f, 0.50f, midY - 0.08f);
                AddSeg(dst, ref count, 0.52f, bodyBot - 0.06f, 0.44f, bodyBot + 0.08f);
                break;
            case '-':
                AddSeg(dst, ref count, 0.22f, midY, 0.78f, midY);
                break;
            case '+':
                AddSeg(dst, ref count, 0.22f, midY, 0.78f, midY);
                AddSeg(dst, ref count, 0.50f, midY - 0.24f, 0.50f, midY + 0.24f);
                break;
            case '/':
                AddSeg(dst, ref count, 0.22f, bodyBot, 0.78f, bodyTop);
                break;
            case '\\':
                AddSeg(dst, ref count, 0.22f, bodyTop, 0.78f, bodyBot);
                break;
            case '|':
                AddSeg(dst, ref count, 0.50f, bodyTop - 0.02f, 0.50f, bodyBot + 0.04f);
                break;
            case '_':
                AddSeg(dst, ref count, 0.14f, bodyBot + 0.04f, 0.86f, bodyBot + 0.04f);
                break;
            case '=':
                AddSeg(dst, ref count, 0.22f, midY - 0.10f, 0.78f, midY - 0.10f);
                AddSeg(dst, ref count, 0.22f, midY + 0.10f, 0.78f, midY + 0.10f);
                break;
            case '!':
                AddSeg(dst, ref count, 0.50f, bodyTop, 0.50f, bodyBot - 0.18f);
                AddSeg(dst, ref count, 0.50f, bodyBot - 0.03f, 0.50f, bodyBot);
                break;
            case '?':
                AddSeg(dst, ref count, 0.26f, bodyTop + 0.12f, 0.38f, bodyTop);
                AddSeg(dst, ref count, 0.38f, bodyTop, 0.64f, bodyTop);
                AddSeg(dst, ref count, 0.64f, bodyTop, 0.76f, bodyTop + 0.12f);
                AddSeg(dst, ref count, 0.76f, bodyTop + 0.12f, 0.76f, midY - 0.08f);
                AddSeg(dst, ref count, 0.76f, midY - 0.08f, 0.50f, midY + 0.04f);
                AddSeg(dst, ref count, 0.50f, midY + 0.04f, 0.50f, bodyBot - 0.18f);
                AddSeg(dst, ref count, 0.50f, bodyBot - 0.03f, 0.50f, bodyBot);
                break;
            case '[':
                AddSeg(dst, ref count, 0.64f, bodyTop, 0.36f, bodyTop);
                AddSeg(dst, ref count, 0.36f, bodyTop, 0.36f, bodyBot);
                AddSeg(dst, ref count, 0.36f, bodyBot, 0.64f, bodyBot);
                break;
            case ']':
                AddSeg(dst, ref count, 0.36f, bodyTop, 0.64f, bodyTop);
                AddSeg(dst, ref count, 0.64f, bodyTop, 0.64f, bodyBot);
                AddSeg(dst, ref count, 0.64f, bodyBot, 0.36f, bodyBot);
                break;
            case '(':
                AddSeg(dst, ref count, 0.64f, bodyTop, 0.42f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.42f, bodyTop + 0.16f, 0.42f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.42f, bodyBot - 0.16f, 0.64f, bodyBot);
                break;
            case ')':
                AddSeg(dst, ref count, 0.36f, bodyTop, 0.58f, bodyTop + 0.16f);
                AddSeg(dst, ref count, 0.58f, bodyTop + 0.16f, 0.58f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.58f, bodyBot - 0.16f, 0.36f, bodyBot);
                break;
            case '%':
                AddSeg(dst, ref count, 0.22f, bodyBot, 0.78f, bodyTop);
                AddSeg(dst, ref count, 0.28f, bodyTop + 0.06f, 0.32f, bodyTop + 0.14f);
                AddSeg(dst, ref count, 0.72f, bodyBot - 0.06f, 0.68f, bodyBot - 0.14f);
                break;
            case '&':
                AddSeg(dst, ref count, 0.70f, bodyBot, 0.24f, bodyTop + 0.18f);
                AddSeg(dst, ref count, 0.24f, bodyTop + 0.18f, 0.40f, bodyTop);
                AddSeg(dst, ref count, 0.40f, bodyTop, 0.60f, bodyTop + 0.12f);
                AddSeg(dst, ref count, 0.60f, bodyTop + 0.12f, 0.20f, bodyBot - 0.16f);
                AddSeg(dst, ref count, 0.20f, bodyBot - 0.16f, 0.38f, bodyBot);
                AddSeg(dst, ref count, 0.38f, bodyBot, 0.78f, midY + 0.06f);
                break;
            case '\u00B0': // degree symbol °
                AddSeg(dst, ref count, 0.42f, bodyTop + 0.02f, 0.58f, bodyTop + 0.02f);
                AddSeg(dst, ref count, 0.58f, bodyTop + 0.02f, 0.64f, bodyTop + 0.12f);
                AddSeg(dst, ref count, 0.64f, bodyTop + 0.12f, 0.58f, bodyTop + 0.22f);
                AddSeg(dst, ref count, 0.58f, bodyTop + 0.22f, 0.42f, bodyTop + 0.22f);
                AddSeg(dst, ref count, 0.42f, bodyTop + 0.22f, 0.36f, bodyTop + 0.12f);
                AddSeg(dst, ref count, 0.36f, bodyTop + 0.12f, 0.42f, bodyTop + 0.02f);
                break;
            case '*':
                AddSeg(dst, ref count, 0.50f, midY - 0.20f, 0.50f, midY + 0.20f);
                AddSeg(dst, ref count, 0.26f, midY - 0.12f, 0.74f, midY + 0.12f);
                AddSeg(dst, ref count, 0.74f, midY - 0.12f, 0.26f, midY + 0.12f);
                break;
            case '#':
                AddSeg(dst, ref count, 0.34f, bodyTop + 0.06f, 0.34f, bodyBot - 0.06f);
                AddSeg(dst, ref count, 0.66f, bodyTop + 0.06f, 0.66f, bodyBot - 0.06f);
                AddSeg(dst, ref count, 0.18f, midY - 0.12f, 0.82f, midY - 0.12f);
                AddSeg(dst, ref count, 0.18f, midY + 0.12f, 0.82f, midY + 0.12f);
                break;
            case '\'':
                AddSeg(dst, ref count, 0.50f, bodyTop, 0.50f, bodyTop + 0.20f);
                break;
            case '"':
                AddSeg(dst, ref count, 0.36f, bodyTop, 0.36f, bodyTop + 0.20f);
                AddSeg(dst, ref count, 0.64f, bodyTop, 0.64f, bodyTop + 0.20f);
                break;
            case '<':
                AddSeg(dst, ref count, 0.74f, midY - 0.22f, 0.24f, midY);
                AddSeg(dst, ref count, 0.24f, midY, 0.74f, midY + 0.22f);
                break;
            case '>':
                AddSeg(dst, ref count, 0.26f, midY - 0.22f, 0.76f, midY);
                AddSeg(dst, ref count, 0.76f, midY, 0.26f, midY + 0.22f);
                break;
            default:
                AddSeg(dst, ref count, 0.24f, bodyTop, 0.76f, bodyTop);
                AddSeg(dst, ref count, 0.76f, bodyTop, 0.76f, bodyBot);
                AddSeg(dst, ref count, 0.76f, bodyBot, 0.24f, bodyBot);
                AddSeg(dst, ref count, 0.24f, bodyBot, 0.24f, bodyTop);
                break;
        }

        return count;
    }

    private static void AppendLowerGlyph(
        Span<StrokeSegment> dst,
        ref int count,
        char upper,
        float xHeightTop,
        float baseY,
        float midY)
    {
        var ascTop = 0.08f;
        switch (upper)
        {
            case 'A':
                AddSeg(dst, ref count, 0.26f, xHeightTop + 0.04f, 0.66f, xHeightTop + 0.04f);
                AddSeg(dst, ref count, 0.66f, xHeightTop + 0.04f, 0.74f, baseY);
                AddSeg(dst, ref count, 0.72f, midY + 0.04f, 0.26f, midY + 0.04f);
                AddSeg(dst, ref count, 0.26f, midY + 0.04f, 0.26f, baseY);
                AddSeg(dst, ref count, 0.26f, baseY, 0.70f, baseY);
                break;
            case 'B':
                AddSeg(dst, ref count, 0.24f, ascTop, 0.24f, baseY);
                AddSeg(dst, ref count, 0.24f, xHeightTop, 0.72f, xHeightTop);
                AddSeg(dst, ref count, 0.72f, xHeightTop, 0.78f, baseY);
                AddSeg(dst, ref count, 0.78f, baseY, 0.24f, baseY);
                break;
            case 'C':
                AddSeg(dst, ref count, 0.76f, xHeightTop + 0.08f, 0.62f, xHeightTop);
                AddSeg(dst, ref count, 0.62f, xHeightTop, 0.34f, xHeightTop);
                AddSeg(dst, ref count, 0.34f, xHeightTop, 0.22f, xHeightTop + 0.14f);
                AddSeg(dst, ref count, 0.22f, xHeightTop + 0.14f, 0.22f, baseY - 0.14f);
                AddSeg(dst, ref count, 0.22f, baseY - 0.14f, 0.34f, baseY);
                AddSeg(dst, ref count, 0.34f, baseY, 0.76f, baseY);
                break;
            case 'D':
                AddSeg(dst, ref count, 0.76f, ascTop, 0.76f, baseY);
                AddSeg(dst, ref count, 0.76f, xHeightTop, 0.26f, xHeightTop);
                AddSeg(dst, ref count, 0.26f, xHeightTop, 0.22f, baseY);
                AddSeg(dst, ref count, 0.22f, baseY, 0.76f, baseY);
                break;
            case 'E':
                AddSeg(dst, ref count, 0.24f, midY + 0.02f, 0.76f, midY + 0.02f);
                AddSeg(dst, ref count, 0.76f, midY + 0.02f, 0.76f, xHeightTop + 0.06f);
                AddSeg(dst, ref count, 0.76f, xHeightTop + 0.06f, 0.60f, xHeightTop);
                AddSeg(dst, ref count, 0.60f, xHeightTop, 0.34f, xHeightTop);
                AddSeg(dst, ref count, 0.34f, xHeightTop, 0.24f, xHeightTop + 0.12f);
                AddSeg(dst, ref count, 0.24f, xHeightTop + 0.12f, 0.24f, baseY - 0.10f);
                AddSeg(dst, ref count, 0.24f, baseY - 0.10f, 0.38f, baseY);
                AddSeg(dst, ref count, 0.38f, baseY, 0.74f, baseY);
                break;
            case 'F':
                AddSeg(dst, ref count, 0.74f, ascTop, 0.48f, ascTop);
                AddSeg(dst, ref count, 0.48f, ascTop, 0.42f, baseY);
                AddSeg(dst, ref count, 0.22f, xHeightTop + 0.06f, 0.68f, xHeightTop + 0.06f);
                break;
            case 'G':
                AddSeg(dst, ref count, 0.76f, xHeightTop, 0.28f, xHeightTop);
                AddSeg(dst, ref count, 0.28f, xHeightTop, 0.24f, midY + 0.10f);
                AddSeg(dst, ref count, 0.24f, midY + 0.10f, 0.76f, midY + 0.10f);
                AddSeg(dst, ref count, 0.76f, xHeightTop, 0.76f, 0.96f);
                AddSeg(dst, ref count, 0.76f, 0.96f, 0.30f, 0.96f);
                break;
            case 'H':
                AddSeg(dst, ref count, 0.24f, ascTop, 0.24f, baseY);
                AddSeg(dst, ref count, 0.24f, xHeightTop + 0.04f, 0.68f, xHeightTop + 0.04f);
                AddSeg(dst, ref count, 0.68f, xHeightTop + 0.04f, 0.76f, xHeightTop + 0.14f);
                AddSeg(dst, ref count, 0.76f, xHeightTop + 0.14f, 0.76f, baseY);
                break;
            case 'I':
                AddSeg(dst, ref count, 0.50f, xHeightTop - 0.14f, 0.50f, xHeightTop - 0.12f);
                AddSeg(dst, ref count, 0.50f, xHeightTop, 0.50f, baseY);
                break;
            case 'J':
                AddSeg(dst, ref count, 0.60f, xHeightTop - 0.14f, 0.60f, xHeightTop - 0.12f);
                AddSeg(dst, ref count, 0.60f, xHeightTop, 0.60f, 0.96f);
                AddSeg(dst, ref count, 0.60f, 0.96f, 0.32f, 0.96f);
                break;
            case 'K':
                AddSeg(dst, ref count, 0.24f, ascTop, 0.24f, baseY);
                AddSeg(dst, ref count, 0.74f, xHeightTop, 0.24f, midY + 0.06f);
                AddSeg(dst, ref count, 0.36f, midY + 0.02f, 0.78f, baseY);
                break;
            case 'L':
                AddSeg(dst, ref count, 0.50f, ascTop, 0.50f, baseY);
                AddSeg(dst, ref count, 0.36f, baseY, 0.66f, baseY);
                break;
            case 'M':
                AddSeg(dst, ref count, 0.16f, xHeightTop, 0.16f, baseY);
                AddSeg(dst, ref count, 0.16f, xHeightTop, 0.50f, xHeightTop);
                AddSeg(dst, ref count, 0.50f, xHeightTop, 0.50f, baseY);
                AddSeg(dst, ref count, 0.50f, xHeightTop, 0.84f, xHeightTop);
                AddSeg(dst, ref count, 0.84f, xHeightTop, 0.84f, baseY);
                break;
            case 'N':
                AddSeg(dst, ref count, 0.24f, xHeightTop, 0.24f, baseY);
                AddSeg(dst, ref count, 0.24f, xHeightTop + 0.02f, 0.68f, xHeightTop + 0.02f);
                AddSeg(dst, ref count, 0.68f, xHeightTop + 0.02f, 0.76f, xHeightTop + 0.12f);
                AddSeg(dst, ref count, 0.76f, xHeightTop + 0.12f, 0.76f, baseY);
                break;
            case 'O':
                AddSeg(dst, ref count, 0.34f, xHeightTop, 0.66f, xHeightTop);
                AddSeg(dst, ref count, 0.66f, xHeightTop, 0.78f, xHeightTop + 0.12f);
                AddSeg(dst, ref count, 0.78f, xHeightTop + 0.12f, 0.78f, baseY - 0.12f);
                AddSeg(dst, ref count, 0.78f, baseY - 0.12f, 0.66f, baseY);
                SegBoxBottom(dst, ref count, 0.34f, baseY, xHeightTop);
                break;
            case 'P':
                AddSeg(dst, ref count, 0.24f, xHeightTop, 0.24f, 0.96f);
                AddSeg(dst, ref count, 0.24f, xHeightTop, 0.72f, xHeightTop);
                AddSeg(dst, ref count, 0.72f, xHeightTop, 0.78f, midY + 0.12f);
                AddSeg(dst, ref count, 0.78f, midY + 0.12f, 0.24f, midY + 0.12f);
                break;
            case 'Q':
                AddSeg(dst, ref count, 0.76f, xHeightTop, 0.76f, 0.96f);
                AddSeg(dst, ref count, 0.76f, xHeightTop, 0.26f, xHeightTop);
                AddSeg(dst, ref count, 0.26f, xHeightTop, 0.22f, midY + 0.12f);
                AddSeg(dst, ref count, 0.22f, midY + 0.12f, 0.76f, midY + 0.12f);
                break;
            case 'R':
                AddSeg(dst, ref count, 0.26f, xHeightTop, 0.26f, baseY);
                AddSeg(dst, ref count, 0.26f, xHeightTop + 0.08f, 0.56f, xHeightTop);
                AddSeg(dst, ref count, 0.56f, xHeightTop, 0.76f, xHeightTop + 0.06f);
                break;
            case 'S':
                AddSeg(dst, ref count, 0.74f, xHeightTop + 0.06f, 0.58f, xHeightTop);
                AddSeg(dst, ref count, 0.58f, xHeightTop, 0.34f, xHeightTop);
                AddSeg(dst, ref count, 0.34f, xHeightTop, 0.24f, xHeightTop + 0.12f);
                AddSeg(dst, ref count, 0.24f, xHeightTop + 0.12f, 0.76f, midY + 0.08f);
                AddSeg(dst, ref count, 0.76f, midY + 0.08f, 0.76f, baseY - 0.10f);
                AddSeg(dst, ref count, 0.76f, baseY - 0.10f, 0.60f, baseY);
                AddSeg(dst, ref count, 0.60f, baseY, 0.26f, baseY);
                break;
            case 'T':
                AddSeg(dst, ref count, 0.46f, ascTop + 0.04f, 0.46f, baseY);
                AddSeg(dst, ref count, 0.46f, baseY, 0.70f, baseY);
                AddSeg(dst, ref count, 0.24f, xHeightTop, 0.70f, xHeightTop);
                break;
            case 'U':
                AddSeg(dst, ref count, 0.24f, xHeightTop, 0.24f, baseY - 0.10f);
                AddSeg(dst, ref count, 0.24f, baseY - 0.10f, 0.38f, baseY);
                AddSeg(dst, ref count, 0.38f, baseY, 0.74f, baseY);
                AddSeg(dst, ref count, 0.74f, baseY, 0.74f, xHeightTop);
                break;
            case 'V':
                AddSeg(dst, ref count, 0.22f, xHeightTop, 0.50f, baseY);
                AddSeg(dst, ref count, 0.50f, baseY, 0.78f, xHeightTop);
                break;
            case 'W':
                AddSeg(dst, ref count, 0.14f, xHeightTop, 0.32f, baseY);
                AddSeg(dst, ref count, 0.32f, baseY, 0.50f, midY + 0.04f);
                AddSeg(dst, ref count, 0.50f, midY + 0.04f, 0.68f, baseY);
                AddSeg(dst, ref count, 0.68f, baseY, 0.86f, xHeightTop);
                break;
            case 'X':
                AddSeg(dst, ref count, 0.22f, xHeightTop, 0.78f, baseY);
                AddSeg(dst, ref count, 0.78f, xHeightTop, 0.22f, baseY);
                break;
            case 'Y':
                AddSeg(dst, ref count, 0.22f, xHeightTop, 0.50f, baseY);
                AddSeg(dst, ref count, 0.78f, xHeightTop, 0.40f, 0.98f);
                break;
            case 'Z':
                AddSeg(dst, ref count, 0.22f, xHeightTop, 0.78f, xHeightTop);
                AddSeg(dst, ref count, 0.78f, xHeightTop, 0.22f, baseY);
                AddSeg(dst, ref count, 0.22f, baseY, 0.78f, baseY);
                break;
        }
    }

    private static void SegBoxBottom(
        Span<StrokeSegment> dst,
        ref int count,
        float x0,
        float baseY,
        float xHeightTop)
    {
        AddSeg(dst, ref count, 0.66f, baseY, x0, baseY);
        AddSeg(dst, ref count, x0, baseY, 0.22f, baseY - 0.12f);
        AddSeg(dst, ref count, 0.22f, baseY - 0.12f, 0.22f, xHeightTop + 0.12f);
        AddSeg(dst, ref count, 0.22f, xHeightTop + 0.12f, x0, xHeightTop);
    }

    private enum AccentKind : byte { None, Acute, Grave, Circumflex, Tilde, Diaeresis, Cedilla }

    private static char StripDiacritic(char ch, out AccentKind accent)
    {
        switch (ch)
        {
            case 'Á': accent = AccentKind.Acute; return 'A';
            case 'À': accent = AccentKind.Grave; return 'A';
            case 'Â': accent = AccentKind.Circumflex; return 'A';
            case 'Ã': accent = AccentKind.Tilde; return 'A';
            case 'Ä': accent = AccentKind.Diaeresis; return 'A';
            case 'É': accent = AccentKind.Acute; return 'E';
            case 'È': accent = AccentKind.Grave; return 'E';
            case 'Ê': accent = AccentKind.Circumflex; return 'E';
            case 'Ë': accent = AccentKind.Diaeresis; return 'E';
            case 'Í': accent = AccentKind.Acute; return 'I';
            case 'Ì': accent = AccentKind.Grave; return 'I';
            case 'Î': accent = AccentKind.Circumflex; return 'I';
            case 'Ï': accent = AccentKind.Diaeresis; return 'I';
            case 'Ó': accent = AccentKind.Acute; return 'O';
            case 'Ò': accent = AccentKind.Grave; return 'O';
            case 'Ô': accent = AccentKind.Circumflex; return 'O';
            case 'Õ': accent = AccentKind.Tilde; return 'O';
            case 'Ö': accent = AccentKind.Diaeresis; return 'O';
            case 'Ú': accent = AccentKind.Acute; return 'U';
            case 'Ù': accent = AccentKind.Grave; return 'U';
            case 'Û': accent = AccentKind.Circumflex; return 'U';
            case 'Ü': accent = AccentKind.Diaeresis; return 'U';
            case 'Ç': accent = AccentKind.Cedilla; return 'C';

            case 'á': accent = AccentKind.Acute; return 'a';
            case 'à': accent = AccentKind.Grave; return 'a';
            case 'â': accent = AccentKind.Circumflex; return 'a';
            case 'ã': accent = AccentKind.Tilde; return 'a';
            case 'ä': accent = AccentKind.Diaeresis; return 'a';
            case 'é': accent = AccentKind.Acute; return 'e';
            case 'è': accent = AccentKind.Grave; return 'e';
            case 'ê': accent = AccentKind.Circumflex; return 'e';
            case 'ë': accent = AccentKind.Diaeresis; return 'e';
            case 'í': accent = AccentKind.Acute; return 'i';
            case 'ì': accent = AccentKind.Grave; return 'i';
            case 'î': accent = AccentKind.Circumflex; return 'i';
            case 'ï': accent = AccentKind.Diaeresis; return 'i';
            case 'ó': accent = AccentKind.Acute; return 'o';
            case 'ò': accent = AccentKind.Grave; return 'o';
            case 'ô': accent = AccentKind.Circumflex; return 'o';
            case 'õ': accent = AccentKind.Tilde; return 'o';
            case 'ö': accent = AccentKind.Diaeresis; return 'o';
            case 'ú': accent = AccentKind.Acute; return 'u';
            case 'ù': accent = AccentKind.Grave; return 'u';
            case 'û': accent = AccentKind.Circumflex; return 'u';
            case 'ü': accent = AccentKind.Diaeresis; return 'u';
            case 'ç': accent = AccentKind.Cedilla; return 'c';

            default:
                accent = AccentKind.None;
                return ch;
        }
    }
}
