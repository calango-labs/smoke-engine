using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// A foot rolled about the ball of its sole: the contact point stays where it is while the heel lifts, the foot yaws
/// and rolls, and the toes stay flat on whatever they stand on. Walking on tiptoe, pushing off and stepping up all
/// plant the ball and move the ankle around it, which is how a leg reaches a target a flat foot could not.
/// </summary>
public static class FootRoll
{
    /// <summary>The rotation of a foot turned about its ball: heel lifted by <paramref name="heelOffRadians"/>, then rolled, then yawed.</summary>
    /// <param name="heelOffRadians">Heel lift about the foot's lateral axis (model X); positive raises the heel (the model faces -Z).</param>
    /// <param name="rollRadians">Roll about the foot's long axis (model Z); positive tips the sole toward the model's left (-X).</param>
    /// <param name="yawRadians">Turn about the vertical (model Y); positive turns the toes toward the model's left.</param>
    public static Quaternion Rotation(float heelOffRadians, float rollRadians, float yawRadians) =>
        Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRadians) *
                             Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rollRadians) *
                             Quaternion.CreateFromAxisAngle(Vector3.UnitX, -heelOffRadians));

    /// <summary>The heel lift, roll and yaw whose <see cref="Rotation"/> is <paramref name="rotation"/> (its inverse).</summary>
    public static void Decompose(Quaternion rotation, out float heelOffRadians, out float rollRadians, out float yawRadians)
    {
        rotation = Quaternion.Normalize(rotation);
        var x = Vector3.Transform(Vector3.UnitX, rotation);
        var y = Vector3.Transform(Vector3.UnitY, rotation);
        var z = Vector3.Transform(Vector3.UnitZ, rotation);
        rollRadians = MathF.Asin(Math.Clamp(x.Y, -1f, 1f));
        yawRadians = MathF.Atan2(-x.Z, x.X);
        heelOffRadians = -MathF.Atan2(-z.Y, y.Y);
    }

    /// <summary>
    /// Places the foot's ankle and rotation so the ball sits on <paramref name="ball"/> with the foot turned by
    /// <paramref name="roll"/> (see <see cref="Rotation"/>) in the frame <paramref name="frame"/>.
    /// </summary>
    /// <param name="ball">Where the ball of the foot goes (the ball joint's position).</param>
    /// <param name="ankleToBallAtRest">Ball joint minus ankle joint with the foot flat, in model space.</param>
    /// <param name="restFootRotation">The foot joint's model rotation with the foot flat and pointing forward.</param>
    /// <param name="roll">The foot's turn about its ball, in model axes (<see cref="Rotation"/>).</param>
    /// <param name="frame">A rotation applied on top of <paramref name="roll"/>, such as a leaning bike's frame.</param>
    /// <param name="ankle">Where the ankle joint goes.</param>
    /// <param name="footRotation">The foot joint's model rotation.</param>
    public static void Solve(Vector3 ball, Vector3 ankleToBallAtRest, Quaternion restFootRotation, Quaternion roll, Quaternion frame,
        out Vector3 ankle, out Quaternion footRotation)
    {
        var turn = Quaternion.Normalize(frame * roll);
        ankle = ball - Vector3.Transform(ankleToBallAtRest, turn);
        footRotation = Quaternion.Normalize(turn * restFootRotation);
    }

    /// <summary>
    /// The toe joint's model rotation that keeps the toes flat on the ground while the foot is lifted off its heel:
    /// the foot's yaw and frame only, not its heel lift or roll.
    /// </summary>
    public static Quaternion FlatToeRotation(Quaternion restToeRotation, float yawRadians, Quaternion frame) =>
        Quaternion.Normalize(frame * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRadians) * restToeRotation);
}
