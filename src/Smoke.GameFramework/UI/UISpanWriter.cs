using System.Globalization;

namespace Smoke.UI;

/// <summary>
/// Allocation-free character buffer builder for HUD readouts, counters, and localized labels.
/// Eliminates repetitive manual <c>CopyTo</c>/<c>TryFormat</c> index tracking across UI panels.
/// </summary>
public ref struct UISpanWriter
{
    private readonly Span<char> _buffer;
    private int _length;

    public UISpanWriter(Span<char> buffer)
    {
        _buffer = buffer;
        _length = 0;
    }

    public readonly int Length => _length;
    public readonly ReadOnlySpan<char> WrittenSpan => _buffer[.._length];

    public void Clear() => _length = 0;

    public void Append(char c)
    {
        if (_length < _buffer.Length)
            _buffer[_length++] = c;
    }

    public void Append(scoped ReadOnlySpan<char> text)
    {
        var count = Math.Min(text.Length, _buffer.Length - _length);
        if (count <= 0)
            return;

        text[..count].CopyTo(_buffer[_length..]);
        _length += count;
    }

    public void AppendInt(int value, scoped ReadOnlySpan<char> format = default)
    {
        if (value.TryFormat(_buffer[_length..], out var written, format, CultureInfo.InvariantCulture))
            _length += written;
    }

    public void AppendFloat(float value, scoped ReadOnlySpan<char> format = default, bool decimalComma = false)
    {
        if (value.TryFormat(_buffer[_length..], out var written, format, CultureInfo.InvariantCulture))
        {
            if (decimalComma)
                _buffer.Slice(_length, written).Replace('.', ',');
            _length += written;
        }
    }

    public void AppendDouble(double value, scoped ReadOnlySpan<char> format = default, bool decimalComma = false)
    {
        if (value.TryFormat(_buffer[_length..], out var written, format, CultureInfo.InvariantCulture))
        {
            if (decimalComma)
                _buffer.Slice(_length, written).Replace('.', ',');
            _length += written;
        }
    }

    public void AppendPercent(int wholePercent)
    {
        var remaining = _buffer.Length - _length;
        if (remaining < 2)
            return;

        if (wholePercent.TryFormat(_buffer.Slice(_length, remaining - 1), out var written, default, CultureInfo.InvariantCulture))
        {
            _length += written;
            _buffer[_length++] = '%';
        }
    }

    public void AppendMassKg(float massKg, bool decimalComma = true)
    {
        AppendFloat(massKg, "F1", decimalComma);
        Append(" kg");
    }

    public void AppendTemperatureCelsius(float celsius, bool decimalComma = true)
    {
        AppendFloat(celsius, "F1", decimalComma);
        Append(" °C");
    }
}
