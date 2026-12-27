using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Per-sample foot contact classification separating foot roll from horizontal sliding.</summary>
public readonly record struct FootContactSample(
    FootContactRegion Region,
    bool Planted,
    Vector3 ContactPoint,
    float SoleHeightMm,
    float RollDegrees,
    float DriftMm);

/// <summary>
/// Allocation-free foot contact tracker using height hysteresis (15 mm enter, 30 mm exit, 50 ms hold)
/// and region-aware re-anchoring so normal heel-to-toe roll is reported in <see cref="FootContactSample.RollDegrees"/>
/// rather than horizontal <see cref="FootContactSample.DriftMm"/>.
/// </summary>
public sealed class FootContactTracker
{
    public const float DefaultEnterHeightMm = 15f;
    public const float DefaultExitHeightMm = 30f;
    public const float DefaultSoleHysteresisMm = 18f;
    public const float DefaultHeelToeHysteresisMm = 4f;
    public const float DefaultMinHoldSeconds = 0.05f;

    private readonly int _footJoint;
    private readonly int _toeJoint;
    private readonly float _restFootY;
    private readonly float _restToeY;
    private float? _startTime;
    private Vector3 _anchor;
    private FootContactRegion _anchorRegion;

    public FootContactTracker(int footJoint, int toeJoint, ReadOnlySpan<Matrix4x4> restModelTransforms)
    {
        if ((uint)footJoint >= (uint)restModelTransforms.Length)
            throw new ArgumentOutOfRangeException(nameof(footJoint));
        if ((uint)toeJoint >= (uint)restModelTransforms.Length)
            throw new ArgumentOutOfRangeException(nameof(toeJoint));

        _footJoint = footJoint;
        _toeJoint = toeJoint;
        _restFootY = restModelTransforms[footJoint].Translation.Y;
        _restToeY = restModelTransforms[toeJoint].Translation.Y;
    }

    public void Reset()
    {
        _startTime = null;
        _anchor = Vector3.Zero;
        _anchorRegion = FootContactRegion.None;
    }

    public FootContactSample Update(ReadOnlySpan<Matrix4x4> modelTransforms, Vector3 worldOffset, float timeSeconds)
    {
        if (modelTransforms.Length <= Math.Max(_footJoint, _toeJoint))
            throw new ArgumentException("Model transform buffer is smaller than foot joint indices.", nameof(modelTransforms));
        ArgumentOutOfRangeException.ThrowIfNotFinite(worldOffset);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(timeSeconds);

        var heel = modelTransforms[_footJoint].Translation + worldOffset - Vector3.UnitY * _restFootY;
        var ball = modelTransforms[_toeJoint].Translation + worldOffset - Vector3.UnitY * _restToeY;

        var heelMm = heel.Y * 1000f;
        var ballMm = ball.Y * 1000f;
        var soleHeightMm = MathF.Min(heelMm, ballMm);
        var horizontalFootSpan = new Vector2(heel.X - ball.X, heel.Z - ball.Z).Length();
        var rollDegrees = float.RadiansToDegrees(MathF.Atan2(heel.Y - ball.Y, MathF.Max(horizontalFootSpan, 1e-4f)));

        if (soleHeightMm > DefaultExitHeightMm)
        {
            _startTime = null;
            _anchorRegion = FootContactRegion.None;
            var flightPoint = ball.Y <= heel.Y ? ball : heel;
            return new FootContactSample(FootContactRegion.None, false, flightPoint, soleHeightMm, rollDegrees, 0f);
        }

        var instantRegion = ClassifyRegion(heelMm, ballMm, _anchorRegion);
        if (_startTime is null)
        {
            if (soleHeightMm <= DefaultEnterHeightMm)
            {
                _startTime = timeSeconds;
                _anchorRegion = instantRegion;
                _anchor = PointForRegion(instantRegion, heel, ball);
            }
            else
            {
                var prePoint = PointForRegion(instantRegion, heel, ball);
                return new FootContactSample(FootContactRegion.None, false, prePoint, soleHeightMm, rollDegrees, 0f);
            }
        }
        else if (instantRegion != _anchorRegion)
        {
            // Re-anchor at the newly grounded pivot when rolling between heel, sole, and toe
            // so ankle elevation during toe-off is not mistaken for horizontal skate.
            _anchorRegion = instantRegion;
            _anchor = PointForRegion(instantRegion, heel, ball);
        }

        var point = PointForRegion(_anchorRegion, heel, ball);
        var planted = timeSeconds - _startTime.Value >= DefaultMinHoldSeconds - 1e-6f;
        var delta = point - _anchor;
        var driftMm = planted ? new Vector2(delta.X, delta.Z).Length() * 1000f : 0f;
        return new FootContactSample(_anchorRegion, planted, point, soleHeightMm, rollDegrees, driftMm);
    }

    private static FootContactRegion ClassifyRegion(float heelMm, float ballMm, FootContactRegion previous)
    {
        if (previous == FootContactRegion.Sole &&
            heelMm <= DefaultSoleHysteresisMm && ballMm <= DefaultSoleHysteresisMm)
            return FootContactRegion.Sole;
        if (heelMm <= DefaultEnterHeightMm && ballMm <= DefaultEnterHeightMm)
            return FootContactRegion.Sole;
        if (previous == FootContactRegion.Heel && heelMm <= ballMm + DefaultHeelToeHysteresisMm)
            return FootContactRegion.Heel;
        if (previous == FootContactRegion.Toe && ballMm <= heelMm + DefaultHeelToeHysteresisMm)
            return FootContactRegion.Toe;
        return heelMm <= ballMm ? FootContactRegion.Heel : FootContactRegion.Toe;
    }

    private static Vector3 PointForRegion(FootContactRegion region, Vector3 heel, Vector3 ball) =>
        region == FootContactRegion.Heel ? heel : ball;
}
