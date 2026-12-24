using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Extensions;

/// <summary>Argument validation for finite floating-point values, vectors, quaternions, and matrices.</summary>
public static class ArgumentOutOfRangeExceptionExtensions
{
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowArgumentOutOfRange(string? paramName) =>
        throw new ArgumentOutOfRangeException(paramName);

    extension(ArgumentOutOfRangeException)
    {
        /// <summary>Rejects NaN and infinity.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfNotFinite(float value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!float.IsFinite(value))
                ThrowArgumentOutOfRange(paramName);
        }

        /// <summary>Rejects NaN and infinity.</summary>
        public static void ThrowIfNotFinite(double value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!double.IsFinite(value))
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a finite value greater than zero.</summary>
        public static void ThrowIfNotFinitePositive(float value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!float.IsFinite(value) || value <= 0f)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a finite value greater than zero.</summary>
        public static void ThrowIfNotFinitePositive(double value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!double.IsFinite(value) || value <= 0d)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a finite value greater than or equal to zero.</summary>
        public static void ThrowIfNotFiniteNonNegative(float value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!float.IsFinite(value) || value < 0f)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a finite value greater than or equal to zero.</summary>
        public static void ThrowIfNotFiniteNonNegative(double value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!double.IsFinite(value) || value < 0d)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a finite value in the inclusive interval bounded by finite min and max.</summary>
        public static void ThrowIfNotInRange(float value, float min, float max,
            [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!float.IsFinite(min) || min > max)
                throw new ArgumentOutOfRangeException(nameof(min));
            if (!float.IsFinite(max))
                throw new ArgumentOutOfRangeException(nameof(max));
            if (!float.IsFinite(value) || value < min || value > max)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a finite value in the inclusive interval bounded by finite min and max.</summary>
        public static void ThrowIfNotInRange(double value, double min, double max,
            [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!double.IsFinite(min) || min > max)
                throw new ArgumentOutOfRangeException(nameof(min));
            if (!double.IsFinite(max))
                throw new ArgumentOutOfRangeException(nameof(max));
            if (!double.IsFinite(value) || value < min || value > max)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Rejects non-finite values and values outside the inclusive interval [0, 1].</summary>
        public static void ThrowIfNotNormalized(
            float value,
            [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!float.IsFinite(value) || value is < 0f or > 1f)
                throw new ArgumentOutOfRangeException(paramName, "Value must be finite and between 0 and 1.");
        }

        /// <summary>Rejects vectors with NaN or infinite components.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfNotFinite(Vector2 value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite)
                ThrowArgumentOutOfRange(paramName);
        }

        /// <summary>Rejects vectors with NaN or infinite components.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfNotFinite(Vector3 value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite)
                ThrowArgumentOutOfRange(paramName);
        }

        /// <summary>Rejects vectors with NaN or infinite components.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfNotFinite(Vector4 value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite)
                ThrowArgumentOutOfRange(paramName);
        }

        /// <summary>Rejects quaternions with NaN or infinite components.</summary>
        public static void ThrowIfNotFinite(Quaternion value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Rejects matrices with NaN or infinite elements.</summary>
        public static void ThrowIfNotFinite(in Matrix4x4 value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Rejects any span containing a vector with NaN or infinite components.</summary>
        public static void ThrowIfAnyNotFinite(ReadOnlySpan<Vector3> values, [CallerArgumentExpression(nameof(values))] string? paramName = null)
        {
            for (var i = 0; i < values.Length; i++)
            {
                if (!values[i].IsAllFinite)
                    throw new ArgumentOutOfRangeException(paramName);
            }
        }

        /// <summary>Requires a finite vector whose squared length meets <paramref name="minLengthSquared"/>.</summary>
        public static void ThrowIfNotFiniteNonZero(Vector3 value, float minLengthSquared = 1e-12f,
            [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite || value.LengthSquared() < minLengthSquared)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a vector whose components are finite and greater than or equal to zero.</summary>
        public static void ThrowIfNotFiniteNonNegative(Vector3 value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite || value.X < 0f || value.Y < 0f || value.Z < 0f)
                throw new ArgumentOutOfRangeException(paramName);
        }

        /// <summary>Requires a vector whose components are finite and greater than zero.</summary>
        public static void ThrowIfNotFinitePositive(Vector3 value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        {
            if (!value.IsAllFinite || value.X <= 0f || value.Y <= 0f || value.Z <= 0f)
                throw new ArgumentOutOfRangeException(paramName);
        }
    }
}
