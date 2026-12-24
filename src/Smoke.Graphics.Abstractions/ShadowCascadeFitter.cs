using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Inputs for fitting directional shadow cascades around the camera frustum and scene bounds.</summary>
public readonly record struct ShadowCascadeFitRequest(
    Vector3 LightDirectionToLight,
    Vector3 ModelCenter,
    float ModelScale,
    BoundingBox3 CameraBounds,
    Vector3 Eye,
    float Aspect,
    float FocalLength,
    float NearPlane,
    float FarPlane,
    float ShadowDistance,
    int CascadeCount,
    int ShadowMapSize,
    float SplitLogWeight = 0.7f,
    float NormalOffsetTexels = 2.0f);

/// <summary>
/// Pure-math directional shadow cascade fitter with texel-snapped orthographic projections and
/// conservative light-space frusta for caster culling.
/// </summary>
public static class ShadowCascadeFitter
{
    public const int MaxCascades = 4;

    public static int FitCascades(
        in ShadowCascadeFitRequest request,
        Span<Matrix4x4> sceneToShadow,
        Span<ViewFrustum> lightVolumes,
        out Vector4 splitDepthsOut,
        out Vector4 texelSizesOut,
        out Vector4 parametersOut)
    {
        splitDepthsOut = default;
        texelSizesOut = default;
        parametersOut = default;

        var scale = request.ModelScale;
        var center = request.ModelCenter;
        var cameraBounds = request.CameraBounds;
        var boundsCenter = (cameraBounds.Min * 0.5f + cameraBounds.Max * 0.5f - center) * scale;
        var boundsRadius = (cameraBounds.Max * 0.5f - cameraBounds.Min * 0.5f).Length() * scale;
        var forward = Vector3.Normalize(-request.Eye);
        var far = MathF.Min(
            MathF.Min(request.FarPlane, request.ShadowDistance),
            Vector3.Dot(boundsCenter - request.Eye, forward) + boundsRadius);
        if (!(far > request.NearPlane) || !float.IsFinite(far) || !(boundsRadius > 0f))
            return 0;

        var cascadeCount = Math.Clamp(request.CascadeCount, 1, MaxCascades);
        var spread = (1f + request.Aspect * request.Aspect) / (request.FocalLength * request.FocalLength);

        // World-space light basis: X and Y span the map, Z points from the light into the scene.
        var lightZ = -request.LightDirectionToLight;
        var upAxis = MathF.Abs(Vector3.Dot(lightZ, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        var lightX = Vector3.Normalize(Vector3.Cross(upAxis, lightZ));
        var lightY = Vector3.Cross(lightZ, lightX);

        var minCornerLightZ = float.PositiveInfinity;
        for (var corner = 0; corner < 8; corner++)
        {
            var point = new Vector3(
                (corner & 1) == 0 ? cameraBounds.Min.X : cameraBounds.Max.X,
                (corner & 2) == 0 ? cameraBounds.Min.Y : cameraBounds.Max.Y,
                (corner & 4) == 0 ? cameraBounds.Min.Z : cameraBounds.Max.Z);
            minCornerLightZ = MathF.Min(minCornerLightZ, Vector3.Dot(point, lightZ));
        }

        Span<float> splitDepths = stackalloc float[MaxCascades];
        Span<float> texelSizes = stackalloc float[MaxCascades];
        splitDepths.Fill(far);
        var ratio = far / request.NearPlane;
        var splitNear = request.NearPlane;
        for (var cascade = 0; cascade < cascadeCount; cascade++)
        {
            float splitFar;
            if (cascade == cascadeCount - 1)
            {
                splitFar = far;
            }
            else
            {
                var p = (cascade + 1f) / cascadeCount;
                var logSplit = request.NearPlane * MathF.Pow(ratio, p);
                var uniformSplit = request.NearPlane + (far - request.NearPlane) * p;
                splitFar = request.SplitLogWeight * logSplit + (1f - request.SplitLogWeight) * uniformSplit;
            }
            splitDepths[cascade] = splitFar;

            // Smallest sphere around the frustum slice [splitNear, splitFar]: corners sit at depth * sqrt(1 + aspect^2) / focal.
            var centerDepth = MathF.Min(splitFar, (splitFar + splitNear) * (1f + spread) * 0.5f);
            var sliceRadius = MathF.Sqrt((splitFar - centerDepth) * (splitFar - centerDepth) + splitFar * splitFar * spread);
            var (sphereCenter, radius) = sliceRadius < boundsRadius
                ? (request.Eye + forward * centerDepth, QuantizeRadius(sliceRadius))
                : (boundsCenter, boundsRadius);

            var worldRadius = radius / scale;
            var worldCenter = sphereCenter / scale + center;
            var texel = 2f * worldRadius / request.ShadowMapSize;
            var centerX = MathF.Floor(Vector3.Dot(worldCenter, lightX) / texel) * texel;
            var centerY = MathF.Floor(Vector3.Dot(worldCenter, lightY) / texel) * texel;
            var centerZ = Vector3.Dot(worldCenter, lightZ);
            var near = MathF.Min(centerZ - worldRadius, minCornerLightZ);
            var farZ = centerZ + worldRadius;
            near -= (farZ - near) * 0.01f;
            var depthRange = farZ - near;
            var worldToShadow = new Matrix4x4(
                lightX.X / worldRadius, lightY.X / worldRadius, lightZ.X / depthRange, 0f,
                lightX.Y / worldRadius, lightY.Y / worldRadius, lightZ.Y / depthRange, 0f,
                lightX.Z / worldRadius, lightY.Z / worldRadius, lightZ.Z / depthRange, 0f,
                -centerX / worldRadius, -centerY / worldRadius, -near / depthRange, 1f);
            sceneToShadow[cascade] = Matrix4x4.CreateScale(1f / scale) * Matrix4x4.CreateTranslation(center) * worldToShadow;
            texelSizes[cascade] = 2f * radius / request.ShadowMapSize;
            lightVolumes[cascade] = new ViewFrustum(worldToShadow);
            splitNear = splitFar;
        }

        for (var cascade = cascadeCount; cascade < MaxCascades; cascade++)
            texelSizes[cascade] = texelSizes[cascadeCount - 1];

        splitDepthsOut = new Vector4(splitDepths[0], splitDepths[1], splitDepths[2], splitDepths[3]);
        texelSizesOut = new Vector4(texelSizes[0], texelSizes[1], texelSizes[2], texelSizes[3]);
        parametersOut = new Vector4(cascadeCount, texelSizes[0], request.NormalOffsetTexels, 1f / request.ShadowMapSize);
        return cascadeCount;
    }

    /// <summary>Rounds a radius up to 1/16 of its power of two so small camera moves keep the same texel size.</summary>
    public static float QuantizeRadius(float radius)
    {
        var step = MathF.Pow(2f, MathF.Floor(MathF.Log2(radius)) - 4f);
        return MathF.Ceiling(radius / step) * step;
    }

    /// <summary>
    /// Builds a perspective Vulkan clip-space ([0, 1] depth, -Y flip) shadow matrix and culling frustum for a spot light.
    /// </summary>
    public static bool FitSpotLight(
        in LocalLight light,
        Vector3 modelCenter,
        float modelScale,
        out Matrix4x4 sceneToShadow,
        out ViewFrustum lightVolume)
    {
        if (!light.CastsShadow || light.OuterCosine <= -0.99f || light.Direction.LengthSquared() < 1e-6f)
        {
            sceneToShadow = Matrix4x4.Identity;
            lightVolume = default;
            return false;
        }

        var originWorld = light.Position;
        var forward = Vector3.Normalize(light.Direction);
        var upRef = light.BeamProfile != LocalLightBeamProfile.Circular && light.UpAxis.LengthSquared() > 1e-6f
            ? Vector3.Normalize(light.UpAxis)
            : (MathF.Abs(Vector3.Dot(forward, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY);
        var rightRaw = Vector3.Cross(forward, upRef);
        if (rightRaw.LengthSquared() < 1e-6f)
        {
            upRef = MathF.Abs(Vector3.Dot(forward, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
            rightRaw = Vector3.Cross(forward, upRef);
        }
        var right = Vector3.Normalize(rightRaw);
        var up = Vector3.Cross(right, forward);

        var far = MathF.Max(0.5f, light.Range);
        // A lamp carried on the body or mounted on a bezel sets its own near plane, avoiding self-occlusion.
        var near = light.ShadowNearMeters > 0f ? MathF.Min(light.ShadowNearMeters, far * 0.5f) : MathF.Min(0.15f, far * 0.1f);
        float fx;
        float fy;
        if (light.BeamProfile != LocalLightBeamProfile.Circular &&
            light.OuterHorizontalTangent > 1e-4f && light.OuterVerticalTangent > 1e-4f)
        {
            fx = 1f / MathF.Max(light.OuterHorizontalTangent, 0.05f);
            fy = 1f / MathF.Max(light.OuterVerticalTangent, 0.05f);
        }
        else
        {
            var halfAngle = MathF.Acos(Math.Clamp(light.OuterCosine, -0.99f, 0.999f));
            var f = 1f / MathF.Max(MathF.Tan(Math.Clamp(halfAngle, 0.05f, 1.48f)), 1e-4f);
            fx = f;
            fy = f;
        }
        var q = far / (far - near);

        var viewWorld = new Matrix4x4(
            right.X, -up.X, forward.X, 0f,
            right.Y, -up.Y, forward.Y, 0f,
            right.Z, -up.Z, forward.Z, 0f,
            -Vector3.Dot(originWorld, right), Vector3.Dot(originWorld, up), -Vector3.Dot(originWorld, forward), 1f);

        var proj = new Matrix4x4(
            fx, 0f, 0f, 0f,
            0f, fy, 0f, 0f,
            0f, 0f, q, 1f,
            0f, 0f, -near * q, 0f);

        var worldToShadow = viewWorld * proj;
        sceneToShadow = Matrix4x4.CreateScale(1f / modelScale) * Matrix4x4.CreateTranslation(modelCenter) * worldToShadow;
        lightVolume = new ViewFrustum(worldToShadow);
        return true;
    }
}
