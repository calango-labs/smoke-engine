namespace Smoke.UI;

/// <summary>
/// Fixed-capacity, zero-allocation text input editing buffer supporting cursor movement,
/// insertion, backspace, and forward delete.
/// </summary>
public sealed class UITextInputBuffer
{
    private readonly char[] _buffer;
    private int _length;
    private int _cursorIndex;

    public UITextInputBuffer(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _buffer = new char[capacity];
    }

    public int Capacity => _buffer.Length;
    public int Length => _length;
    public int CursorIndex => _cursorIndex;
    public ReadOnlySpan<char> WrittenSpan => _buffer.AsSpan(0, _length);

    public void Clear()
    {
        _length = 0;
        _cursorIndex = 0;
    }

    public void SetText(ReadOnlySpan<char> text)
    {
        var copyCount = Math.Min(text.Length, _buffer.Length);
        text[..copyCount].CopyTo(_buffer);
        _length = copyCount;
        _cursorIndex = copyCount;
    }

    public bool TryInsert(char ch)
    {
        if (_length >= _buffer.Length || char.IsControl(ch))
            return false;

        if (_cursorIndex < _length)
            Array.Copy(_buffer, _cursorIndex, _buffer, _cursorIndex + 1, _length - _cursorIndex);

        _buffer[_cursorIndex++] = ch;
        _length++;
        return true;
    }

    public bool Backspace()
    {
        if (_cursorIndex <= 0)
            return false;

        if (_cursorIndex < _length)
            Array.Copy(_buffer, _cursorIndex, _buffer, _cursorIndex - 1, _length - _cursorIndex);

        _cursorIndex--;
        _length--;
        return true;
    }

    public bool Delete()
    {
        if (_cursorIndex >= _length)
            return false;

        if (_cursorIndex + 1 < _length)
            Array.Copy(_buffer, _cursorIndex + 1, _buffer, _cursorIndex, _length - _cursorIndex - 1);

        _length--;
        return true;
    }

    public void MoveCursor(int delta) =>
        _cursorIndex = Math.Clamp(_cursorIndex + delta, 0, _length);

    public void MoveHome() => _cursorIndex = 0;
    public void MoveEnd() => _cursorIndex = _length;
}
