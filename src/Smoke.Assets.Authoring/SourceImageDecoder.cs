using Smoke.Graphics.Abstractions;
using StbImageSharp;
using System.Runtime.ExceptionServices;

namespace Smoke.Assets;

/// <summary>Decodes both image formats of glTF. Cooked assets store decoded textures, so games never need it.</summary>
internal sealed class SourceImageDecoder : IImageDecoder
{
    public static SourceImageDecoder Instance { get; } = new();

    public RgbaTextureImage Decode(ImportedImage image, TextureColorSpace? colorSpace = null) =>
        image.Format == ImportedImageFormat.Jpeg
            ? DecodeJpeg(image, colorSpace ?? image.ColorSpace)
            : PngImageDecoder.Instance.Decode(image, colorSpace);

    /// <summary>Decodes every image on the thread pool.</summary>
    public RgbaTextureImage[] DecodeAll(ReadOnlySpan<ImportedImage> images, TextureColorSpace? colorSpace = null)
    {
        var source = images.ToArray();
        var result = new RgbaTextureImage[source.Length];
        try
        {
            Parallel.For(0, source.Length, i => result[i] = Decode(source[i], colorSpace));
        }
        catch (AggregateException exception)
        {
            // Callers tell a broken image from an unsupported one by the exception type.
            ExceptionDispatchInfo.Throw(exception.Flatten().InnerExceptions[0]);
        }
        return result;
    }

    private static RgbaTextureImage DecodeJpeg(ImportedImage image, TextureColorSpace colorSpace)
    {
        var bytes = image.Bytes.ToArray();
        var info = Read(image.Name, () => ImageInfo.FromStream(new JpegStream(bytes)))
            ?? throw new InvalidDataException($"JPEG '{image.Name}' has no valid header.");
        if (info.Width > PngImageDecoder.MaximumDimension || info.Height > PngImageDecoder.MaximumDimension)
            throw new NotSupportedException(
                $"JPEG '{image.Name}' exceeds {PngImageDecoder.MaximumDimension}×{PngImageDecoder.MaximumDimension} pixels.");
        var decoded = Read(image.Name, () => ImageResult.FromStream(new JpegStream(bytes), ColorComponents.RedGreenBlueAlpha));
        return new RgbaTextureImage(decoded.Width, decoded.Height, decoded.Data, colorSpace);
    }

    private static T Read<T>(string name, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The library reports malformed files with several exception types, such as IndexOutOfRangeException.
            throw new InvalidDataException($"JPEG '{name}' is corrupt: {exception.Message}", exception);
        }
    }

    /// <summary>Fails when the decoder keeps reading after the end, because the library can loop forever on a truncated file.</summary>
    private sealed class JpegStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        // Some valid files lack the end marker, so the decoder may look for it.
        private const int MaximumReadsPastEnd = 64;
        private int _readsPastEnd;

        public override int ReadByte()
        {
            var value = base.ReadByte();
            CheckProgress(value >= 0);
            return value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            CheckProgress(read > 0 || count == 0);
            return read;
        }

        private void CheckProgress(bool progressed)
        {
            if (!progressed && ++_readsPastEnd > MaximumReadsPastEnd)
                throw new EndOfStreamException("The file is truncated.");
        }
    }
}
