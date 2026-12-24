namespace Smoke.UI;

public static class SelectionNavigation
{
    public static int Wrap(int index, int delta, int count)
    {
        var next = (index + (long)delta) % count;
        return (int)(next < 0 ? next + count : next);
    }
}
