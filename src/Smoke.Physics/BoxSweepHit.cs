using System.Numerics;

namespace Smoke.Physics;

/// <summary>The first blocking contact along a box sweep.</summary>
/// <param name="Fraction">The portion of the requested displacement traveled, from zero to one.</param>
/// <param name="Normal">The obstacle's outward unit face normal, or zero for an initial overlap.</param>
/// <param name="StartsOverlapping">Whether the box interiors already overlap before the sweep.</param>
public readonly record struct BoxSweepHit(float Fraction, Vector3 Normal, bool StartsOverlapping);
