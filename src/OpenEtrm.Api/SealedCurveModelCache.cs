using System.Globalization;
using System.Text.Json;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

/// <summary>
/// Strict immutable revision identity for caching compiled <see cref="CurveModel"/> instances (P48B).
/// </summary>
public readonly record struct SealedCurveModelKey(Guid CatalogId, Guid DefinitionRevisionId, long Generation);

/// <summary>
/// Bounded, thread-safe O(1) LRU cache for immutable sealed <see cref="CurveModel"/> revisions.
/// Draft, mutable, or unsealed revisions are NEVER cached and NEVER served from cache.
/// Callers must always enforce PostgreSQL RLS and D375 visibility before consulting this cache.
/// </summary>
public sealed class SealedCurveModelCache
{
    public const int DefaultCapacity = 64;

    private readonly record struct CacheEntry(
        SealedCurveModelKey Key,
        ReferenceRevision? ReferenceRevision,
        CurveModel Model);

    private readonly int capacity;
    private readonly Lock gate = new();
    private readonly Dictionary<SealedCurveModelKey, LinkedListNode<CacheEntry>> entries;
    private readonly LinkedList<CacheEntry> lru = new();
    private long hits;
    private long misses;

    public SealedCurveModelCache(int capacity = DefaultCapacity)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "SealedCurveModelCache capacity must be at least 1.");
        this.capacity = capacity;
        entries = new Dictionary<SealedCurveModelKey, LinkedListNode<CacheEntry>>(capacity);
    }

    public int Capacity => capacity;

    public int Count
    {
        get
        {
            lock (gate) return entries.Count;
        }
    }

    public long Hits => Interlocked.Read(ref hits);

    public long Misses => Interlocked.Read(ref misses);

    public static bool IsCacheable(SealedCurveModelKey key, string? revisionState) =>
        string.Equals(revisionState, "sealed", StringComparison.Ordinal)
        && key.CatalogId != Guid.Empty
        && key.DefinitionRevisionId != Guid.Empty
        && key.Generation >= 0;

    internal static bool TryReadRevisionGeneration(JsonElement revisionRow, out long generation)
    {
        if (revisionRow.ValueKind == JsonValueKind.Object && revisionRow.TryGetProperty("generation", out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out generation) && generation >= 0)
                return true;
            if (prop.ValueKind == JsonValueKind.String
                && long.TryParse(prop.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out generation)
                && generation >= 0)
                return true;
        }
        generation = 0;
        return false;
    }

    public bool TryGet(
        SealedCurveModelKey key,
        string? revisionState,
        out CurveModel? model,
        ReferenceRevision? expectedReference = null)
    {
        // Draft/non-sealed revisions are NEVER served from cache.
        if (!IsCacheable(key, revisionState))
        {
            model = null;
            return false;
        }

        lock (gate)
        {
            if (entries.TryGetValue(key, out var node)
                && (expectedReference is null || node.Value.ReferenceRevision == expectedReference))
            {
                PromoteToFront(node);
                Interlocked.Increment(ref hits);
                model = node.Value.Model;
                return true;
            }
        }

        Interlocked.Increment(ref misses);
        model = null;
        return false;
    }

    public bool TryAdd(
        SealedCurveModelKey key,
        string? revisionState,
        CurveModel model,
        ReferenceRevision? referenceRevision = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!IsCacheable(key, revisionState))
            return false;

        lock (gate)
        {
            if (entries.TryGetValue(key, out var existing))
            {
                existing.Value = new CacheEntry(key, referenceRevision, model);
                PromoteToFront(existing);
                return true;
            }

            InsertAtFrontAndEvict(new CacheEntry(key, referenceRevision, model));
            return true;
        }
    }

    public CurveModel GetOrAdd(
        SealedCurveModelKey key,
        string? revisionState,
        Func<CurveModel> factory,
        ReferenceRevision? referenceRevision = null)
    {
        ArgumentNullException.ThrowIfNull(factory);

        // Critical safety invariant: draft/mutable revisions bypass cache completely.
        if (!IsCacheable(key, revisionState))
            return factory();

        lock (gate)
        {
            if (entries.TryGetValue(key, out var existing)
                && (referenceRevision is null || existing.Value.ReferenceRevision == referenceRevision))
            {
                PromoteToFront(existing);
                Interlocked.Increment(ref hits);
                return existing.Value.Model;
            }
        }

        Interlocked.Increment(ref misses);
        var built = factory();
        ArgumentNullException.ThrowIfNull(built);

        lock (gate)
        {
            if (entries.TryGetValue(key, out var raced)
                && (referenceRevision is null || raced.Value.ReferenceRevision == referenceRevision))
            {
                PromoteToFront(raced);
                return raced.Value.Model;
            }

            if (entries.TryGetValue(key, out var prior))
            {
                prior.Value = new CacheEntry(key, referenceRevision, built);
                PromoteToFront(prior);
                return built;
            }

            InsertAtFrontAndEvict(new CacheEntry(key, referenceRevision, built));
            return built;
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
            lru.Clear();
        }
    }

    private void PromoteToFront(LinkedListNode<CacheEntry> node)
    {
        if (!ReferenceEquals(lru.First, node))
        {
            lru.Remove(node);
            lru.AddFirst(node);
        }
    }

    private void InsertAtFrontAndEvict(CacheEntry entry)
    {
        var node = new LinkedListNode<CacheEntry>(entry);
        lru.AddFirst(node);
        entries[entry.Key] = node;
        while (entries.Count > capacity && lru.Last is { } oldest)
        {
            lru.RemoveLast();
            entries.Remove(oldest.Value.Key);
        }
    }
}
