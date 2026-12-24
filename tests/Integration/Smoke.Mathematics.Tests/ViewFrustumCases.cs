using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Mathematics.Tests;

internal static class ViewFrustumCases
{
    public static void ValidateClipBoundaries()
    {
        var frustum = new ViewFrustum(Matrix4x4.Identity);
        var box = new BoundingBox3(new Vector3(-0.25f), new Vector3(0.25f));
        Vector3[] contacts =
        [
            new(-1.25f, 0f, 0.5f), new(1.25f, 0f, 0.5f),
            new(0f, -1.25f, 0.5f), new(0f, 1.25f, 0.5f),
            new(0f, 0f, -0.25f), new(0f, 0f, 1.25f)
        ];
        var interior = new Vector3(0f, 0f, 0.5f);
        foreach (var contact in contacts)
        {
            var outside = contact + (contact - interior) * 0.1f;
            if (!frustum.Intersects(box, new Transform3(contact, Quaternion.Identity, Vector3.One)) ||
                frustum.Intersects(box, new Transform3(outside, Quaternion.Identity, Vector3.One)))
                throw new InvalidOperationException($"Unexpected visibility at clip boundary {contact}.");
        }
    }

    public static void ValidateTransformedBounds()
    {
        var bounds = new BoundingBox3(new Vector3(-3f, -0.5f, -1f), new Vector3(1f, 0.75f, 0.75f));
        var rotation = Quaternion.CreateFromYawPitchRoll(0.7f, -0.4f, 1.3f);
        var view = Matrix4x4.CreateLookAt(new Vector3(3f, 2f, 8f), new Vector3(1f, 0.5f, 0f), Vector3.UnitY);
        foreach (var aspect in new[] { 0.65f, 2.3f })
        {
            var worldToClip = view * Matrix4x4.CreatePerspectiveFieldOfView(1f, aspect, 0.1f, 50f);
            var frustum = new ViewFrustum(worldToClip);
            for (var x = -16; x <= 16; x += 2)
                for (var y = -8; y <= 8; y += 4)
                    for (var z = -60; z <= 10; z += 5)
                    {
                        var pose = new Transform3(new Vector3(x, y, z), rotation, new Vector3(0.8f, 2f, -0.7f));
                        var expected = AreCornersVisible(bounds, pose.ToMatrix() * worldToClip);
                        var prepared = new ViewFrustum.TransformedBox(in bounds, in pose);
                        if (frustum.Intersects(bounds, pose) != expected || frustum.Intersects(in prepared) != expected)
                            throw new InvalidOperationException($"Frustum and transformed corners disagree at {pose.Position}, aspect {aspect}.");
                    }
        }
    }

    public static void ValidateLinearColorAndOklab()
    {
        var midSrgb = LinearColor.FromSrgb(0.5f, 0.5f, 0.5f);
        if (MathF.Abs(midSrgb.R - 0.21404114f) > 1e-4f || MathF.Abs(midSrgb.ToSrgb().X - 0.5f) > 1e-4f)
            throw new InvalidOperationException("sRGB transfer roundtrip failed.");

        var warm = LinearColor.FromKelvin(2800f);
        var cool = LinearColor.FromKelvin(9000f);
        if (!(warm.R > warm.B && cool.B > cool.R))
            throw new InvalidOperationException("Kelvin color temperature did not produce warm/cool balance.");

        var blended = LinearColor.LerpOklab(LinearColor.FromSrgbHex(0xFF8000), LinearColor.FromSrgbHex(0x0060FF), 0.5f);
        if (!blended.ToVector3().IsAllFinite || blended.R <= 0f || blended.G <= 0f || blended.B <= 0f)
            throw new InvalidOperationException("Oklab perceptual interpolation produced invalid linear RGB.");
    }

    private static bool AreCornersVisible(BoundingBox3 bounds, Matrix4x4 boxToClip)
    {
        var outsideAllCorners = 0b11_1111;
        for (var corner = 0; corner < 8; corner++)
        {
            var position = new Vector4(
                (corner & 1) == 0 ? bounds.Min.X : bounds.Max.X,
                (corner & 2) == 0 ? bounds.Min.Y : bounds.Max.Y,
                (corner & 4) == 0 ? bounds.Min.Z : bounds.Max.Z, 1f);
            var clip = Vector4.Transform(position, boxToClip);
            var outside = (clip.X < -clip.W ? 1 : 0) |
                (clip.X > clip.W ? 2 : 0) |
                (clip.Y < -clip.W ? 4 : 0) |
                (clip.Y > clip.W ? 8 : 0) |
                (clip.Z < 0f ? 16 : 0) |
                (clip.Z > clip.W ? 32 : 0);
            outsideAllCorners &= outside;
        }
        return outsideAllCorners == 0;
    }
}
