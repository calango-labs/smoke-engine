using System.Numerics;

namespace Smoke.Audio.Vorbis;

/// <summary>
/// Radix-2 FFT-based Inverse MDCT and Vorbis slope window generator (zero allocations during transform).
/// Implements the Vorbis I Inverse MDCT (Section 4.3.6) for power-of-two block sizes <c>64..8192</c>.
/// </summary>
internal sealed class VorbisImdct
{
    private readonly int _n;
    private readonly int _n2;
    private readonly int _n4;
    private readonly int _log2N4;

    private readonly float[] _twiddleCos;
    private readonly float[] _twiddleSin;
    private readonly float[] _fftCos;
    private readonly float[] _fftSin;
    private readonly int[] _bitReverse;

    private readonly float[] _real;
    private readonly float[] _imag;
    private readonly float[] _dct;

    /// <summary>Vorbis slope window for half-block (<c>N/2</c> samples).</summary>
    public readonly float[] Window;

    public VorbisImdct(int blockSize)
    {
        if (blockSize < 64 || blockSize > 8192 || !BitOperations.IsPow2(blockSize))
            throw new ArgumentOutOfRangeException(nameof(blockSize));

        _n = blockSize;
        _n2 = blockSize >> 1;
        _n4 = blockSize >> 2;
        _log2N4 = BitOperations.TrailingZeroCount(_n4);

        _twiddleCos = new float[_n4];
        _twiddleSin = new float[_n4];
        for (var k = 0; k < _n4; k++)
        {
            var angle = (2.0 * Math.PI / _n) * (k + 0.125);
            _twiddleCos[k] = (float)Math.Cos(angle);
            _twiddleSin[k] = (float)Math.Sin(angle);
        }

        _fftCos = new float[_n4 >> 1];
        _fftSin = new float[_n4 >> 1];
        for (var k = 0; k < _fftCos.Length; k++)
        {
            var angle = -2.0 * Math.PI * k / _n4;
            _fftCos[k] = (float)Math.Cos(angle);
            _fftSin[k] = (float)Math.Sin(angle);
        }

        _bitReverse = new int[_n4];
        for (var i = 0; i < _n4; i++)
            _bitReverse[i] = (int)VorbisBitReader.ReverseBits((uint)i, _log2N4);

        _real = new float[_n4];
        _imag = new float[_n4];
        _dct = new float[_n2];

        Window = new float[_n2];
        for (var i = 0; i < _n2; i++)
        {
            var s = Math.Sin(Math.PI * (i + 0.5) / _n);
            Window[i] = (float)Math.Sin(0.5 * Math.PI * s * s);
        }
    }

    public int BlockSize => _n;

    /// <summary>
    /// Computes the Vorbis I Inverse MDCT in-place: reads <c>N/2</c> spectral coefficients from <c>buffer[0..N/2]</c>
    /// and writes <c>N</c> time-domain samples into <c>buffer[0..N]</c>.
    /// </summary>
    public void Transform(Span<float> buffer)
    {
        var n2 = _n2;
        var n4 = _n4;

        // 1. Pre-twiddle: pack N/2 real coefficients into N/4 complex values (bit-reversed order).
        for (var k = 0; k < n4; k++)
        {
            var re = buffer[2 * k];
            var im = buffer[n2 - 1 - 2 * k];
            var c = _twiddleCos[k];
            var s = _twiddleSin[k];

            var rev = _bitReverse[k];
            _real[rev] = re * c + im * s;
            _imag[rev] = im * c - re * s;
        }

        // 2. In-place radix-2 DIT FFT of size N/4.
        for (var size = 2; size <= n4; size <<= 1)
        {
            var half = size >> 1;
            var step = n4 / size;
            for (var i = 0; i < n4; i += size)
            {
                for (var j = 0; j < half; j++)
                {
                    var twIdx = j * step;
                    var wr = _fftCos[twIdx];
                    var wi = _fftSin[twIdx];

                    var u = i + j;
                    var v = u + half;

                    var tr = wr * _real[v] - wi * _imag[v];
                    var ti = wr * _imag[v] + wi * _real[v];

                    _real[v] = _real[u] - tr;
                    _imag[v] = _imag[u] - ti;
                    _real[u] += tr;
                    _imag[u] += ti;
                }
            }
        }

        // 3. Post-twiddle into DCT-IV output u[0..N/2-1].
        for (var m = 0; m < n4; m++)
        {
            var r = _real[m];
            var im = _imag[m];
            var c = _twiddleCos[m];
            var s = _twiddleSin[m];

            _dct[2 * m] = r * c + im * s;
            _dct[n2 - 1 - 2 * m] = -(im * c - r * s);
        }

        // 4. Unfold DCT-IV into N time-domain IMDCT samples using Vorbis I symmetry.
        var n34 = n2 + n4;
        for (var i = 0; i < n4; i++)
        {
            buffer[i] = _dct[n4 + i];
            buffer[n4 + i] = -_dct[n2 - 1 - i];
            buffer[n2 + i] = -_dct[n4 - 1 - i];
            buffer[n34 + i] = -_dct[i];
        }
    }
}
