namespace Smoke.GameFramework.Input;

/// <summary>Retains a press until the simulation consumes or clears it.</summary>
public struct BufferedPress
{
    private bool _pending;

    public void Capture(bool pressed) => _pending |= pressed;

    public bool Consume()
    {
        var pending = _pending;
        _pending = false;
        return pending;
    }
}
