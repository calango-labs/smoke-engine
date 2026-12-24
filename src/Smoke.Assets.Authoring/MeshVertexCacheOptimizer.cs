namespace Smoke.Assets;

/// <summary>
/// Tom Forsyth linear-speed post-transform vertex cache optimizer and sequential vertex-fetch compactor.
/// Native AOT compatible and deterministic.
/// </summary>
public static class MeshVertexCacheOptimizer
{
    private const int MaxCacheSize = 64;
    private const float CacheDecayPower = 1.5f;
    private const float LastTriScore = 0.75f;
    private const float ValenceBoostScale = 2.0f;
    private const float ValenceBoostPower = 0.5f;

    public static float ComputeAcmr(ReadOnlySpan<uint> indices, int cacheSize = 32)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("Index buffer length must be a multiple of 3.", nameof(indices));
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheSize, 3);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cacheSize, MaxCacheSize);

        var triCount = indices.Length / 3;
        if (triCount == 0)
            return 0f;

        Span<uint> cache = stackalloc uint[cacheSize];
        cache.Fill(uint.MaxValue);
        var misses = 0;
        var nextSlot = 0;

        for (var i = 0; i < indices.Length; i++)
        {
            var v = indices[i];
            var hit = false;
            for (var c = 0; c < cacheSize; c++)
            {
                if (cache[c] == v)
                {
                    hit = true;
                    break;
                }
            }
            if (!hit)
            {
                misses++;
                cache[nextSlot] = v;
                nextSlot = (nextSlot + 1) % cacheSize;
            }
        }

        return (float)misses / triCount;
    }

    public static void OptimizeIndices(
        ReadOnlySpan<uint> indices,
        int vertexCount,
        Span<uint> outputIndices,
        int cacheSize = 32)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("Index buffer length must be a multiple of 3.", nameof(indices));
        if (outputIndices.Length < indices.Length)
            throw new ArgumentException("Output span must be at least as large as the input indices.", nameof(outputIndices));
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheSize, 3);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cacheSize, MaxCacheSize);

        var triCount = indices.Length / 3;
        if (triCount == 0)
            return;

        var liveCount = new int[vertexCount];
        for (var i = 0; i < indices.Length; i++)
        {
            var v = indices[i];
            if (v >= (uint)vertexCount)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Index {v} exceeds vertexCount {vertexCount}.");
            liveCount[v]++;
        }

        var vertTriOffset = new int[vertexCount + 1];
        for (var v = 0; v < vertexCount; v++)
            vertTriOffset[v + 1] = vertTriOffset[v] + liveCount[v];

        var vertTriList = new int[indices.Length];
        var writeCursor = new int[vertexCount];
        Array.Copy(vertTriOffset, writeCursor, vertexCount);
        for (var t = 0; t < triCount; t++)
        {
            var b = t * 3;
            vertTriList[writeCursor[indices[b]]++] = t;
            vertTriList[writeCursor[indices[b + 1]]++] = t;
            vertTriList[writeCursor[indices[b + 2]]++] = t;
        }

        var cachePos = new int[vertexCount];
        Array.Fill(cachePos, -1);
        var vertScore = new float[vertexCount];
        for (var v = 0; v < vertexCount; v++)
            vertScore[v] = ComputeVertexScore(-1, liveCount[v], cacheSize);

        var emitted = new bool[triCount];
        var triScore = new float[triCount];
        var bestTri = -1;
        var bestScore = -1f;
        for (var t = 0; t < triCount; t++)
        {
            var b = t * 3;
            var s = vertScore[indices[b]] + vertScore[indices[b + 1]] + vertScore[indices[b + 2]];
            triScore[t] = s;
            if (s > bestScore)
            {
                bestScore = s;
                bestTri = t;
            }
        }

        Span<int> cache = stackalloc int[MaxCacheSize + 3];
        cache.Fill(-1);
        var currentCacheLen = 0;
        var scanCursor = 0;
        var outPos = 0;

        for (var emittedCount = 0; emittedCount < triCount; emittedCount++)
        {
            if (bestTri < 0)
            {
                bestScore = -1f;
                for (var t = scanCursor; t < triCount; t++)
                {
                    if (emitted[t])
                    {
                        if (t == scanCursor)
                            scanCursor++;
                        continue;
                    }
                    if (triScore[t] > bestScore)
                    {
                        bestScore = triScore[t];
                        bestTri = t;
                    }
                }
            }

            var chosen = bestTri;
            emitted[chosen] = true;
            var baseIdx = chosen * 3;
            uint v0 = indices[baseIdx];
            uint v1 = indices[baseIdx + 1];
            uint v2 = indices[baseIdx + 2];
            outputIndices[outPos++] = v0;
            outputIndices[outPos++] = v1;
            outputIndices[outPos++] = v2;

            liveCount[v0]--;
            liveCount[v1]--;
            liveCount[v2]--;

            InsertIntoCache((int)v0, cache, ref currentCacheLen, cachePos);
            InsertIntoCache((int)v1, cache, ref currentCacheLen, cachePos);
            InsertIntoCache((int)v2, cache, ref currentCacheLen, cachePos);

            bestTri = -1;
            bestScore = -1f;
            for (var c = 0; c < currentCacheLen; c++)
            {
                var v = cache[c];
                var newPos = c < cacheSize ? c : -1;
                cachePos[v] = newPos;
                var newScore = ComputeVertexScore(newPos, liveCount[v], cacheSize);
                var delta = newScore - vertScore[v];
                vertScore[v] = newScore;

                var start = vertTriOffset[v];
                var end = vertTriOffset[v + 1];
                for (var k = start; k < end; k++)
                {
                    var t = vertTriList[k];
                    if (emitted[t])
                        continue;
                    triScore[t] += delta;
                    if (triScore[t] > bestScore)
                    {
                        bestScore = triScore[t];
                        bestTri = t;
                    }
                }

                if (newPos < 0)
                    cache[c] = -1;
            }
            if (currentCacheLen > cacheSize)
                currentCacheLen = cacheSize;
        }
    }

    public static int CompactVertices<TVertex>(
        ReadOnlySpan<TVertex> vertices,
        Span<uint> indices,
        Span<TVertex> outputVertices)
    {
        if (outputVertices.Length < vertices.Length)
            throw new ArgumentException("Output vertex span must be at least as large as the input vertices.", nameof(outputVertices));

        var remap = new int[vertices.Length];
        Array.Fill(remap, -1);
        var nextVertex = 0;

        for (var i = 0; i < indices.Length; i++)
        {
            var oldIdx = indices[i];
            if (oldIdx >= (uint)vertices.Length)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Index {oldIdx} exceeds vertex count {vertices.Length}.");

            var mapped = remap[oldIdx];
            if (mapped < 0)
            {
                mapped = nextVertex++;
                remap[oldIdx] = mapped;
                outputVertices[mapped] = vertices[(int)oldIdx];
            }
            indices[i] = (uint)mapped;
        }

        return nextVertex;
    }

    private static void InsertIntoCache(int vertex, Span<int> cache, ref int cacheLen, int[] cachePos)
    {
        var existing = cachePos[vertex];
        var limit = existing >= 0 ? existing : cacheLen;
        for (var i = limit; i > 0; i--)
            cache[i] = cache[i - 1];
        cache[0] = vertex;
        if (existing < 0)
            cacheLen++;
    }

    private static float ComputeVertexScore(int cachePosition, int activeTris, int cacheSize)
    {
        if (activeTris <= 0)
            return -1f;

        float score;
        if (cachePosition < 0)
            score = 0f;
        else if (cachePosition < 3)
            score = LastTriScore;
        else
        {
            var scaler = 1.0f / (cacheSize - 3);
            score = MathF.Pow(1.0f - (cachePosition - 3) * scaler, CacheDecayPower);
        }

        return score + ValenceBoostScale * MathF.Pow(activeTris, -ValenceBoostPower);
    }
}
