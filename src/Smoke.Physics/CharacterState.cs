using System.Numerics;

namespace Smoke.Physics;

/// <summary>A character's movement request for one fixed step.</summary>
/// <param name="HorizontalVelocity">Desired velocity in meters per second: X maps to world X and Y to world Z.</param>
/// <param name="Jump">
/// Requests a jump while the button is held. It applies when the character starts the step grounded, so by default a
/// held request jumps again after each landing. <see cref="CharacterControllerSettings.CoyoteTime"/> and
/// <see cref="CharacterControllerSettings.MaxAirJumps"/> allow it in the air and make each jump need a new press.
/// </param>
public readonly record struct CharacterInput(Vector2 HorizontalVelocity, bool Jump = false);

/// <summary>A character's resolved state after a step.</summary>
/// <param name="Position">The world-space bottom of the capsule (the feet).</param>
/// <param name="Velocity">The displacement this step divided by its duration.</param>
/// <param name="IsGrounded">Whether a walkable surface supports the character.</param>
/// <param name="GroundNormal">The supporting surface's unit normal, or +Y while airborne.</param>
public readonly record struct CharacterState(Vector3 Position, Vector3 Velocity, bool IsGrounded, Vector3 GroundNormal);
