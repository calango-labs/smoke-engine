using System.Numerics;

namespace Smoke.Animation;

/// <summary>A joint index with the local rotation it takes in a pose, such as a finger's curl in a fist.</summary>
public readonly record struct JointRotation(int Joint, Quaternion Rotation);
