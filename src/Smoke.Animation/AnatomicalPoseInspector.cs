using System.Numerics;

namespace Smoke.Animation;

/// <summary>Per-pose anatomical excursion and capsule self-intersection diagnostics.</summary>
public readonly record struct AnatomicalPoseDiagnostics(
    float PeakJointExcessDegrees,
    string? WorstJoint,
    float PeakSelfIntersectionMm,
    string? WorstIntersectionPair,
    bool HasInversion, string? LocalInversionJoint = null);

/// <summary>
/// Allocation-free anatomical joint envelope and non-neighbor capsule self-intersection inspector.
/// </summary>
public sealed class AnatomicalPoseInspector
{
    public const float MaxKneeFlexionDegrees = 145f;
    public const float MaxElbowFlexionDegrees = 150f;
    public const float MaxShoulderElevationDegrees = 160f;
    public const float KneeInversionMinFlexionDegrees = 5f;

    private readonly record struct CapsuleDef(int StartJoint, int EndJoint, float Radius);
    private readonly record struct CapsulePair(int A, int B, string Label);

    private readonly int _hips;
    private readonly int _spine2;
    private readonly int _leftUpLeg;
    private readonly int _leftLeg;
    private readonly int _leftFoot;
    private readonly int _rightUpLeg;
    private readonly int _rightLeg;
    private readonly int _rightFoot;
    private readonly int _leftArm;
    private readonly int _leftForeArm;
    private readonly int _leftHand;
    private readonly int _rightArm;
    private readonly int _rightForeArm;
    private readonly int _rightHand;
    private readonly float _forwardCrossSign;
    private readonly Vector3 _leftBendAxis;
    private readonly Vector3 _rightBendAxis;
    private readonly CapsuleDef[] _capsules;
    private readonly CapsulePair[] _pairs;

    private AnatomicalPoseInspector(
        int hips, int spine2,
        int leftUpLeg, int leftLeg, int leftFoot,
        int rightUpLeg, int rightLeg, int rightFoot,
        int leftArm, int leftForeArm, int leftHand,
        int rightArm, int rightForeArm, int rightHand,
        float forwardCrossSign, Vector3 leftBendAxis, Vector3 rightBendAxis,
        CapsuleDef[] capsules,
        CapsulePair[] pairs)
    {
        _hips = hips;
        _spine2 = spine2;
        _leftUpLeg = leftUpLeg;
        _leftLeg = leftLeg;
        _leftFoot = leftFoot;
        _rightUpLeg = rightUpLeg;
        _rightLeg = rightLeg;
        _rightFoot = rightFoot;
        _leftArm = leftArm;
        _leftForeArm = leftForeArm;
        _leftHand = leftHand;
        _rightArm = rightArm;
        _rightForeArm = rightForeArm;
        _rightHand = rightHand;
        _forwardCrossSign = forwardCrossSign;
        _leftBendAxis = leftBendAxis;
        _rightBendAxis = rightBendAxis;
        _capsules = capsules;
        _pairs = pairs;
    }

    public static AnatomicalPoseInspector? TryCreate(Skeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);

        var hips = FindJoint(skeleton, "mixamorig:Hips", "Hips");
        var spine2 = FindJoint(skeleton, "mixamorig:Spine2", "Spine2");
        if (spine2 < 0) spine2 = FindJoint(skeleton, "mixamorig:Spine1", "Spine1");
        if (spine2 < 0) spine2 = FindJoint(skeleton, "mixamorig:Spine", "Spine");
        var neck = FindJoint(skeleton, "mixamorig:Neck", "Neck");
        var head = FindJoint(skeleton, "mixamorig:Head", "Head");

        var lUpLeg = FindJoint(skeleton, "mixamorig:LeftUpLeg", "LeftUpLeg");
        var lLeg = FindJoint(skeleton, "mixamorig:LeftLeg", "LeftLeg");
        var lFoot = FindJoint(skeleton, "mixamorig:LeftFoot", "LeftFoot");
        var lToe = FindJoint(skeleton, "mixamorig:LeftToeBase", "LeftToeBase");

        var rUpLeg = FindJoint(skeleton, "mixamorig:RightUpLeg", "RightUpLeg");
        var rLeg = FindJoint(skeleton, "mixamorig:RightLeg", "RightLeg");
        var rFoot = FindJoint(skeleton, "mixamorig:RightFoot", "RightFoot");
        var rToe = FindJoint(skeleton, "mixamorig:RightToeBase", "RightToeBase");

        var lArm = FindJoint(skeleton, "mixamorig:LeftArm", "LeftArm");
        var lForeArm = FindJoint(skeleton, "mixamorig:LeftForeArm", "LeftForeArm");
        var lHand = FindJoint(skeleton, "mixamorig:LeftHand", "LeftHand");

        var rArm = FindJoint(skeleton, "mixamorig:RightArm", "RightArm");
        var rForeArm = FindJoint(skeleton, "mixamorig:RightForeArm", "RightForeArm");
        var rHand = FindJoint(skeleton, "mixamorig:RightHand", "RightHand");

        if (hips < 0 || spine2 < 0 ||
            lUpLeg < 0 || lLeg < 0 || lFoot < 0 ||
            rUpLeg < 0 || rLeg < 0 || rFoot < 0 ||
            lArm < 0 || lForeArm < 0 || lHand < 0 ||
            rArm < 0 || rForeArm < 0 || rHand < 0)
        {
            return null;
        }

        var rest = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, rest);
        var restUp = NormalizeOrDefault(rest[spine2].Translation - rest[hips].Translation, Vector3.UnitY);
        var restSide = NormalizeOrDefault(rest[rUpLeg].Translation - rest[lUpLeg].Translation, Vector3.UnitX);
        var restForwardHint = -Vector3.UnitZ;
        if (lToe >= 0 && rToe >= 0)
        {
            var footDir = ((rest[lToe].Translation - rest[lFoot].Translation) +
                           (rest[rToe].Translation - rest[rFoot].Translation)) * 0.5f;
            restForwardHint = NormalizeOrDefault(new Vector3(footDir.X, 0f, footDir.Z), -Vector3.UnitZ);
        }
        var forwardCrossSign = Vector3.Dot(Vector3.Cross(restUp, restSide), restForwardHint) >= 0f ? 1f : -1f;

        // Indices: 0=Torso, 1=LeftThigh, 2=RightThigh, 3=LeftShin, 4=RightShin,
        //          5=LeftArm, 6=RightArm, 7=LeftForeArm, 8=RightForeArm, 9=Head (optional).
        var capsules = new CapsuleDef[neck >= 0 && head >= 0 ? 10 : 9];
        capsules[0] = new(hips, spine2, 0.13f);
        capsules[1] = new(lUpLeg, lLeg, 0.085f);
        capsules[2] = new(rUpLeg, rLeg, 0.085f);
        capsules[3] = new(lLeg, lFoot, 0.060f);
        capsules[4] = new(rLeg, rFoot, 0.060f);
        capsules[5] = new(lArm, lForeArm, 0.055f);
        capsules[6] = new(rArm, rForeArm, 0.055f);
        capsules[7] = new(lForeArm, lHand, 0.045f);
        capsules[8] = new(rForeArm, rHand, 0.045f);
        if (capsules.Length == 10)
            capsules[9] = new(neck, head, 0.10f);

        var pairList = new List<CapsulePair>
        {
            new(7, 0, "LeftForeArm/Torso"),
            new(8, 0, "RightForeArm/Torso"),
            new(7, 8, "LeftForeArm/RightForeArm"),
            new(5, 6, "LeftArm/RightArm"),
            new(7, 1, "LeftForeArm/LeftThigh"),
            new(8, 2, "RightForeArm/RightThigh"),
            new(1, 2, "LeftThigh/RightThigh"),
            new(3, 4, "LeftShin/RightShin")
        };
        if (capsules.Length == 10)
        {
            pairList.Add(new(7, 9, "LeftForeArm/Head"));
            pairList.Add(new(8, 9, "RightForeArm/Head"));
        }

        Vector3 BendAxis(int thigh)
        {
            var rotation = PoseEdit.ModelRotation(rest[thigh]);
            return Vector3.Transform(restForwardHint, Quaternion.Inverse(rotation));
        }

        return new AnatomicalPoseInspector(
            hips, spine2,
            lUpLeg, lLeg, lFoot,
            rUpLeg, rLeg, rFoot,
            lArm, lForeArm, lHand,
            rArm, rForeArm, rHand,
            forwardCrossSign, BendAxis(lUpLeg), BendAxis(rUpLeg),
            capsules,
            [.. pairList]);
    }

    /// <summary>Evaluates joint limits and capsule self-intersections from model-space transforms. Allocation-free.</summary>
    public AnatomicalPoseDiagnostics Evaluate(ReadOnlySpan<Matrix4x4> modelTransforms)
    {
        if (modelTransforms.Length <= Math.Max(_spine2, Math.Max(_leftHand, _rightHand)))
            throw new ArgumentException("Model transform buffer is smaller than required skeleton joints.", nameof(modelTransforms));

        var up = NormalizeOrDefault(modelTransforms[_spine2].Translation - modelTransforms[_hips].Translation, Vector3.UnitY);
        var side = NormalizeOrDefault(modelTransforms[_rightUpLeg].Translation - modelTransforms[_leftUpLeg].Translation, Vector3.UnitX);
        var bodyForward = NormalizeOrDefault(_forwardCrossSign * Vector3.Cross(up, side), -Vector3.UnitZ);

        var peakExcess = 0f;
        string? worstJoint = null;
        var hasInversion = false;

        CheckKnee("LeftKnee", modelTransforms, _leftUpLeg, _leftLeg, _leftFoot, bodyForward, ref peakExcess, ref worstJoint, ref hasInversion);
        CheckKnee("RightKnee", modelTransforms, _rightUpLeg, _rightLeg, _rightFoot, bodyForward, ref peakExcess, ref worstJoint, ref hasInversion);
        CheckHinge("LeftElbow", modelTransforms, _leftArm, _leftForeArm, _leftHand, MaxElbowFlexionDegrees, ref peakExcess, ref worstJoint);
        CheckHinge("RightElbow", modelTransforms, _rightArm, _rightForeArm, _rightHand, MaxElbowFlexionDegrees, ref peakExcess, ref worstJoint);
        CheckShoulder("LeftShoulder", modelTransforms, _leftArm, _leftForeArm, up, ref peakExcess, ref worstJoint);
        CheckShoulder("RightShoulder", modelTransforms, _rightArm, _rightForeArm, up, ref peakExcess, ref worstJoint);

        var peakIntersectionMm = 0f;
        string? worstPair = null;

        for (var i = 0; i < _pairs.Length; i++)
        {
            ref readonly var pair = ref _pairs[i];
            ref readonly var capA = ref _capsules[pair.A];
            ref readonly var capB = ref _capsules[pair.B];

            var dist = SegmentDistance(
                modelTransforms[capA.StartJoint].Translation,
                modelTransforms[capA.EndJoint].Translation,
                modelTransforms[capB.StartJoint].Translation,
                modelTransforms[capB.EndJoint].Translation);
            var depthMm = (capA.Radius + capB.Radius - dist) * 1000f;
            if (depthMm > peakIntersectionMm)
            {
                peakIntersectionMm = depthMm;
                worstPair = pair.Label;
            }
        }

        // Independent diagnostic. A torso turn alone must not redefine the knee hinge.
        string? localInversion = Inverted(modelTransforms, _leftUpLeg, _leftLeg, _leftFoot, _leftBendAxis)
            ? "LeftKnee" : Inverted(modelTransforms, _rightUpLeg, _rightLeg, _rightFoot, _rightBendAxis) ? "RightKnee" : null;
        return new AnatomicalPoseDiagnostics(peakExcess, worstJoint, peakIntersectionMm, worstPair, hasInversion, localInversion);

        static bool Inverted(ReadOnlySpan<Matrix4x4> pose, int hip, int knee, int foot, Vector3 localForward)
        {
            var thigh = NormalizeOrDefault(pose[knee].Translation - pose[hip].Translation, -Vector3.UnitY);
            var shin = NormalizeOrDefault(pose[foot].Translation - pose[knee].Translation, -Vector3.UnitY);
            var forward = Vector3.TransformNormal(localForward, pose[hip]);
            var pole = forward - thigh * Vector3.Dot(forward, thigh);
            return Vector3.Dot(shin, NormalizeOrDefault(pole, Vector3.Zero)) >
                MathF.Sin(float.DegreesToRadians(KneeInversionMinFlexionDegrees));
        }

        static void CheckKnee(string label, ReadOnlySpan<Matrix4x4> transforms, int hipJ, int kneeJ, int footJ, Vector3 forward,
            ref float maxExcess, ref string? maxLabel, ref bool inverted)
        {
            var hipPos = transforms[hipJ].Translation;
            var kneePos = transforms[kneeJ].Translation;
            var footPos = transforms[footJ].Translation;
            var thigh = NormalizeOrDefault(kneePos - hipPos, -Vector3.UnitY);
            var shin = NormalizeOrDefault(footPos - kneePos, -Vector3.UnitY);
            var angle = float.RadiansToDegrees(MathF.Acos(Math.Clamp(Vector3.Dot(thigh, shin), -1f, 1f)));
            var excess = MathF.Max(0f, angle - MaxKneeFlexionDegrees);

            var bend = kneePos - (hipPos + footPos) * 0.5f;
            if (angle > KneeInversionMinFlexionDegrees && Vector3.Dot(bend, forward) < -0.015f)
            {
                inverted = true;
                excess = MathF.Max(excess, angle);
            }
            if (excess > maxExcess)
            {
                maxExcess = excess;
                maxLabel = label;
            }
        }

        static void CheckHinge(string label, ReadOnlySpan<Matrix4x4> transforms, int aJ, int bJ, int cJ, float limitDeg,
            ref float maxExcess, ref string? maxLabel)
        {
            var a = transforms[aJ].Translation;
            var b = transforms[bJ].Translation;
            var c = transforms[cJ].Translation;
            var ab = NormalizeOrDefault(b - a, -Vector3.UnitY);
            var bc = NormalizeOrDefault(c - b, -Vector3.UnitY);
            var angle = float.RadiansToDegrees(MathF.Acos(Math.Clamp(Vector3.Dot(ab, bc), -1f, 1f)));
            var excess = MathF.Max(0f, angle - limitDeg);
            if (excess > maxExcess)
            {
                maxExcess = excess;
                maxLabel = label;
            }
        }

        static void CheckShoulder(string label, ReadOnlySpan<Matrix4x4> transforms, int armJ, int foreArmJ, Vector3 bodyUp,
            ref float maxExcess, ref string? maxLabel)
        {
            var armDir = NormalizeOrDefault(transforms[foreArmJ].Translation - transforms[armJ].Translation, -bodyUp);
            var elevation = float.RadiansToDegrees(MathF.Acos(Math.Clamp(Vector3.Dot(-bodyUp, armDir), -1f, 1f)));
            var excess = MathF.Max(0f, elevation - MaxShoulderElevationDegrees);
            if (excess > maxExcess)
            {
                maxExcess = excess;
                maxLabel = label;
            }
        }
    }

    private static float SegmentDistance(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
    {
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        var a = Vector3.Dot(d1, d1);
        var e = Vector3.Dot(d2, d2);
        var f = Vector3.Dot(d2, r);
        float s, t;

        if (a <= 1e-10f && e <= 1e-10f)
            return Vector3.Distance(p1, p2);
        if (a <= 1e-10f)
        {
            s = 0f;
            t = Math.Clamp(f / e, 0f, 1f);
        }
        else
        {
            var c = Vector3.Dot(d1, r);
            if (e <= 1e-10f)
            {
                t = 0f;
                s = Math.Clamp(-c / a, 0f, 1f);
            }
            else
            {
                var b = Vector3.Dot(d1, d2);
                var denom = a * e - b * b;
                s = denom != 0f ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                t = (b * s + f) / e;
                if (t < 0f)
                {
                    t = 0f;
                    s = Math.Clamp(-c / a, 0f, 1f);
                }
                else if (t > 1f)
                {
                    t = 1f;
                    s = Math.Clamp((b - c) / a, 0f, 1f);
                }
            }
        }

        var closest1 = p1 + d1 * s;
        var closest2 = p2 + d2 * t;
        return Vector3.Distance(closest1, closest2);
    }

    private static Vector3 NormalizeOrDefault(Vector3 v, Vector3 fallback)
    {
        var lenSq = v.LengthSquared();
        return lenSq > 1e-10f ? v / MathF.Sqrt(lenSq) : fallback;
    }

    private static int FindJoint(Skeleton skeleton, string primary, string fallback)
    {
        var index = skeleton.IndexOf(primary);
        return index >= 0 ? index : skeleton.IndexOf(fallback);
    }
}
