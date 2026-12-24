namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Allocation-free sorting helpers for front-to-back opaque draw ordering.
/// </summary>
public static class DepthSort
{
    private const int InsertionSortThreshold = 24;

    /// <summary>
    /// Sorts <paramref name="keys"/> and <paramref name="values"/> in ascending key order without allocating on the heap.
    /// </summary>
    public static void SortAscending<T>(Span<float> keys, Span<T> values)
    {
        if (keys.Length != values.Length)
            throw new ArgumentException("Key and value spans must have identical length.", nameof(values));
        if (keys.Length <= 1)
            return;

        QuickSort(keys, values, 0, keys.Length - 1);
    }

    private static void QuickSort<T>(Span<float> keys, Span<T> values, int lo, int hi)
    {
        while (lo < hi)
        {
            if (hi - lo < InsertionSortThreshold)
            {
                InsertionSort(keys, values, lo, hi);
                return;
            }

            var mid = lo + ((hi - lo) >> 1);
            OrderThree(keys, values, lo, mid, hi);
            var pivot = keys[mid];
            Swap(keys, values, mid, hi - 1);

            var i = lo;
            var j = hi - 1;
            while (true)
            {
                while (keys[++i] < pivot) { }
                while (keys[--j] > pivot) { }
                if (i >= j)
                    break;
                Swap(keys, values, i, j);
            }

            Swap(keys, values, i, hi - 1);

            // Recurse on smaller partition to guarantee O(log N) stack depth.
            if (i - lo < hi - i)
            {
                QuickSort(keys, values, lo, i - 1);
                lo = i + 1;
            }
            else
            {
                QuickSort(keys, values, i + 1, hi);
                hi = i - 1;
            }
        }
    }

    private static void InsertionSort<T>(Span<float> keys, Span<T> values, int lo, int hi)
    {
        for (var i = lo + 1; i <= hi; i++)
        {
            var key = keys[i];
            var val = values[i];
            var j = i - 1;
            while (j >= lo && keys[j] > key)
            {
                keys[j + 1] = keys[j];
                values[j + 1] = values[j];
                j--;
            }
            keys[j + 1] = key;
            values[j + 1] = val;
        }
    }

    private static void OrderThree<T>(Span<float> keys, Span<T> values, int a, int b, int c)
    {
        if (keys[a] > keys[b]) Swap(keys, values, a, b);
        if (keys[b] > keys[c]) Swap(keys, values, b, c);
        if (keys[a] > keys[b]) Swap(keys, values, a, b);
    }

    private static void Swap<T>(Span<float> keys, Span<T> values, int i, int j)
    {
        (keys[i], keys[j]) = (keys[j], keys[i]);
        (values[i], values[j]) = (values[j], values[i]);
    }
}
