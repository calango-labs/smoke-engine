namespace Smoke.Localization;

/// <summary>Immutable indexed translations. Games provide locale order, key order and fallback.</summary>
public sealed class LocalizedTextCatalog
{
    private readonly string?[][] _tables;
    private readonly int _fallback;

    public LocalizedTextCatalog(string?[][] tables, int fallback)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)fallback, (uint)tables.Length);
        ArgumentNullException.ThrowIfNull(tables[fallback]);
        _fallback = fallback;
        KeyCount = tables[fallback].Length;
        ArgumentOutOfRangeException.ThrowIfZero(KeyCount);
        _tables = new string?[tables.Length][];
        for (var i = 0; i < tables.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(tables[i]);
            ArgumentOutOfRangeException.ThrowIfNotEqual(tables[i].Length, KeyCount);
            _tables[i] = (string?[])tables[i].Clone();
        }
    }

    public int KeyCount { get; }
    public int LocaleCount => _tables.Length;

    public string Get(int key, int locale)
    {
        if ((uint)key >= (uint)KeyCount)
            return string.Empty;
        var table = (uint)locale < (uint)_tables.Length ? _tables[locale] : _tables[_fallback];
        return table[key] ?? _tables[_fallback][key] ?? string.Empty;
    }
}
