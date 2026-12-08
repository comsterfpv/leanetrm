using System.Collections.Immutable;
using System.Data;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

public sealed record CurveGridDefinition(
    Guid CatalogId,
    Guid DefinitionRevisionId,
    Guid GridId,
    string Code,
    Guid ReferenceCatalogId,
    Guid ReferenceRevisionId,
    string QuoteCode,
    int NodeCount,
    int TenorCount,
    string TopologyFormat,
    ImmutableArray<byte> LayoutSha256,
    ImmutableArray<byte> TopologyPayload,
    Guid ActorId,
    DateTimeOffset RecordedAt);

public sealed record CurveGridDefineReceipt(
    Guid CatalogId,
    Guid DefinitionRevisionId,
    Guid GridId,
    string Code,
    ImmutableArray<byte> LayoutSha256,
    bool Created);

public sealed record CurveGridSlabPublishReceipt(
    Guid SlabId,
    long PublicationOrder,
    ImmutableArray<byte> PayloadSha256,
    bool Replayed);

public sealed record CurveGridSlabHeader(
    Guid SlabId,
    Guid DefinitionRevisionId,
    Guid GridId,
    DateOnly BusinessDate,
    string SourceCode,
    string SourceEventId,
    string SourceRevisionId,
    string Role,
    string PublicationState,
    DateTimeOffset ObservedAt,
    DateTimeOffset ReceivedAt,
    Guid? CorrectsSlabId,
    long PublicationOrder,
    DateTimeOffset KnownFrom,
    string PayloadFormat,
    ImmutableArray<byte> PayloadSha256);

public sealed record CurveGridSlabRecord(
    CurveGridSlabHeader Header,
    CurveGridSlab Slab);

public sealed record CurveGridSlabSummaryRecord(
    CurveGridSlabHeader Header,
    CurveGridSlabSummary Summary,
    CurveGridSlab? Slab);

/// <summary>
/// Typed binary <see cref="NpgsqlDataReader"/> repository for P48B <c>market_data.curve_grids</c>
/// and <c>market_data.curve_grid_slabs</c> (zero <c>row_to_json</c> / JSON re-parsing).
/// Enforces D238 idempotency, D282 set-based RLS, D375 commit-certified cutoffs, expected grid
/// dimensions, and constant-time SHA-256 binary payload verification.
/// </summary>
public sealed class CurveGridSlabStore(Guid catalog)
{
    public async Task<CurveGridDefineReceipt> DefineGrid(
        NpgsqlConnection connection,
        Guid definitionRevisionId,
        Guid gridId,
        string code,
        string quoteCode,
        int nodeCount,
        int tenorCount,
        ReadOnlyMemory<byte> topologyPayload,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(quoteCode);
        if (topologyPayload.IsEmpty)
            throw new MarketDataException("curve_grid_topology", "Curve grid topology payload cannot be empty.");
        var layoutHash = CurveGridSlabCodec.ComputeGridLayoutHash(topologyPayload.Span);

        await using var command = new NpgsqlCommand("""
            SELECT catalog_id, definition_revision_id, grid_id, code, layout_sha256, created
            FROM market_data.define_curve_grid($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = catalog, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = definitionRevisionId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = gridId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = code, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = quoteCode, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = nodeCount, NpgsqlDbType = NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter { Value = tenorCount, NpgsqlDbType = NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter { Value = CurveGridSlabCodec.TopologyFormat, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = layoutHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = UnwrapByteArray(topologyPayload), NpgsqlDbType = NpgsqlDbType.Bytea });

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await reader.ReadAsync(ct))
            throw new MarketDataException("curve_grid_define", "Curve grid definition returned no receipt.");

        return new CurveGridDefineReceipt(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetString(3),
            ImmutableCollectionsMarshal.AsImmutableArray(reader.GetFieldValue<byte[]>(4)),
            reader.GetBoolean(5));
    }

    public async Task<CurveGridDefinition?> ReadGrid(NpgsqlConnection connection, Guid gridId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand("""
            SELECT catalog_id, definition_revision_id, grid_id, code::text,
                   reference_catalog_id, reference_revision_id, quote_code::text,
                   node_count, tenor_count, topology_format, layout_sha256, topology_payload,
                   actor_id, recorded_at::timestamptz
            FROM market_data.curve_grids
            WHERE catalog_id = $1 AND grid_id = $2
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = catalog, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = gridId, NpgsqlDbType = NpgsqlDbType.Uuid });

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var catalogId = reader.GetGuid(0);
        var definitionRevisionId = reader.GetGuid(1);
        var returnedGridId = reader.GetGuid(2);
        var code = reader.GetString(3);
        var refCatalogId = reader.GetGuid(4);
        var refRevisionId = reader.GetGuid(5);
        var quoteCode = reader.GetString(6);
        var nodeCount = reader.GetInt32(7);
        var tenorCount = reader.GetInt32(8);
        var topologyFormat = reader.GetString(9);
        var layoutSha256 = reader.GetFieldValue<byte[]>(10);
        var topologyPayload = reader.GetFieldValue<byte[]>(11);
        var actorId = reader.GetGuid(12);
        var recordedAt = reader.GetFieldValue<DateTimeOffset>(13);

        var actualHash = CurveGridSlabCodec.ComputeGridLayoutHash(topologyPayload);
        if (layoutSha256.Length != 32 || !CryptographicOperations.FixedTimeEquals(actualHash, layoutSha256))
            throw new MarketDataException("curve_grid_topology", "Stored curve grid topology failed SHA-256 layout verification.");

        return new CurveGridDefinition(
            catalogId,
            definitionRevisionId,
            returnedGridId,
            code,
            refCatalogId,
            refRevisionId,
            quoteCode,
            nodeCount,
            tenorCount,
            topologyFormat,
            ImmutableCollectionsMarshal.AsImmutableArray(layoutSha256),
            ImmutableCollectionsMarshal.AsImmutableArray(topologyPayload),
            actorId,
            recordedAt);
    }

    public async Task<CurveGridSlabPublishReceipt> PublishSlab(
        NpgsqlConnection connection,
        DateOnly businessDate,
        Guid slabId,
        Guid gridId,
        string sourceCode,
        string sourceEventId,
        string sourceRevisionId,
        string role,
        string publicationState,
        DateTimeOffset observedAt,
        DateTimeOffset receivedAt,
        Guid? correctsSlabId,
        ReadOnlyMemory<byte> encodedPayload,
        CancellationToken ct,
        (int NodeCount, int TenorCount)? expectedDimensions = null,
        ReadOnlyMemory<byte>? expectedGridHash = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(sourceCode);
        ArgumentNullException.ThrowIfNull(sourceEventId);
        ArgumentNullException.ThrowIfNull(sourceRevisionId);
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(publicationState);

        // Fail-fast binary validation (including expected dimensions and gridHash when provided) before DB locks.
        CurveGridSlab decoded = (expectedDimensions, expectedGridHash) switch
        {
            ({ } dims, { } hash) => CurveGridSlabCodec.Decode(encodedPayload.Span, dims.NodeCount, dims.TenorCount, hash.Span),
            (null, { } hash) => CurveGridSlabCodec.Decode(encodedPayload.Span, hash.Span),
            ({ } dims, null) => ValidateDecodedDimensions(CurveGridSlabCodec.Decode(encodedPayload.Span), dims.NodeCount, dims.TenorCount),
            (null, null) => CurveGridSlabCodec.Decode(encodedPayload.Span)
        };
        var sha256 = decoded.PayloadSha256.ToArray();

        await using var command = new NpgsqlCommand("""
            SELECT slab_id, publication_order, payload_sha256, replayed
            FROM market_data.publish_curve_grid_slab(
                $1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15
            )
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = catalog, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = businessDate, NpgsqlDbType = NpgsqlDbType.Date });
        command.Parameters.Add(new NpgsqlParameter { Value = slabId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = gridId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = sourceCode, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = sourceEventId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = sourceRevisionId, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = role, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = publicationState, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = observedAt.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = receivedAt.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = correctsSlabId.HasValue ? correctsSlabId.Value : DBNull.Value,
            NpgsqlDbType = NpgsqlDbType.Uuid
        });
        command.Parameters.Add(new NpgsqlParameter { Value = CurveGridSlabCodec.PayloadFormat, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = sha256, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = UnwrapByteArray(encodedPayload), NpgsqlDbType = NpgsqlDbType.Bytea });

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await reader.ReadAsync(ct))
            throw new MarketDataException("curve_grid_slab_publish", "Curve grid slab publish returned no receipt.");

        return new CurveGridSlabPublishReceipt(
            reader.GetGuid(0),
            reader.GetInt64(1),
            ImmutableCollectionsMarshal.AsImmutableArray(reader.GetFieldValue<byte[]>(2)),
            reader.GetBoolean(3));
    }

    public async Task<CurveGridSlabRecord?> ReadSlabAtCutoff(
        NpgsqlConnection connection,
        Guid gridId,
        DateOnly businessDate,
        string role,
        DateTimeOffset cutoff,
        ReadOnlyMemory<byte>? expectedGridHash,
        CancellationToken ct,
        (int NodeCount, int TenorCount)? expectedDimensions = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(role);

        await using var command = new NpgsqlCommand("""
            SELECT slab_id, definition_revision_id, grid_id, business_date,
                   source_code, source_event_id, source_revision_id,
                   role, publication_state, observed_at, received_at,
                   corrects_slab_id, publication_order, known_from,
                   payload_format, payload_sha256, payload
            FROM market_data.read_curve_grid_slab($1,$2,$3,$4,$5)
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = catalog, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = gridId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = businessDate, NpgsqlDbType = NpgsqlDbType.Date });
        command.Parameters.Add(new NpgsqlParameter { Value = role, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = cutoff.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var header = ReadHeader(reader);
        var payloadBytes = reader.GetFieldValue<byte[]>(16);
        if (header.PayloadFormat != CurveGridSlabCodec.PayloadFormat)
            throw new MarketDataException("curve_grid_slab_format",
                $"Unsupported curve grid slab payload format '{header.PayloadFormat}'.");

        var slab = (expectedDimensions, expectedGridHash) switch
        {
            ({ } dims, { } hash) => CurveGridSlabCodec.Decode(payloadBytes, dims.NodeCount, dims.TenorCount, hash.Span, header.PayloadSha256.AsSpan()),
            (null, { } hash) => CurveGridSlabCodec.Decode(payloadBytes, hash.Span, header.PayloadSha256.AsSpan()),
            ({ } dims, null) => CurveGridSlabCodec.DecodeWithDigest(payloadBytes, dims.NodeCount, dims.TenorCount, header.PayloadSha256.AsSpan()),
            (null, null) => CurveGridSlabCodec.DecodeWithDigest(payloadBytes, header.PayloadSha256.AsSpan())
        };

        return new CurveGridSlabRecord(header, slab);
    }

    public async Task<ImmutableArray<CurveGridSlabHeader>> ReadSlabHeadersInRange(
        NpgsqlConnection connection,
        Guid gridId,
        DateOnly fromDate,
        DateOnly throughDate,
        string role,
        DateTimeOffset cutoff,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(role);
        if (fromDate > throughDate)
            throw new MarketDataException("curve_grid_read_input", "The start date must be on or before the end date.");

        await using var command = new NpgsqlCommand("""
            SELECT slab_id, definition_revision_id, grid_id, business_date,
                   source_code, source_event_id, source_revision_id,
                   role, publication_state, observed_at, received_at,
                   corrects_slab_id, publication_order, known_from,
                   payload_format, payload_sha256
            FROM market_data.read_curve_grid_slab_headers($1,$2,$3,$4,$5,$6)
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = catalog, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = gridId, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = fromDate, NpgsqlDbType = NpgsqlDbType.Date });
        command.Parameters.Add(new NpgsqlParameter { Value = throughDate, NpgsqlDbType = NpgsqlDbType.Date });
        command.Parameters.Add(new NpgsqlParameter { Value = role, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = cutoff.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        var headers = ImmutableArray.CreateBuilder<CurveGridSlabHeader>();
        while (await reader.ReadAsync(ct))
            headers.Add(ReadHeader(reader));
        return headers.ToImmutable();
    }

    public async Task<CurveGridSlabSummaryRecord?> ReadSlabById(
        NpgsqlConnection connection,
        DateOnly businessDate,
        Guid slabId,
        DateTimeOffset? cutoff,
        bool includePoints,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (slabId == Guid.Empty)
            return null;

        // Step 1: Metadata-only lookup by exact partitioned primary key (catalog_id, business_date, slab_id).
        // Prunes to the single monthly partition and NEVER fetches or double-transfers s.payload before
        // visibility, certification, and cutoff checks succeed.
        async Task<(CurveGridSlabHeader? Header, DateTimeOffset? KnownFrom, Guid GridId, string Role)?> FetchMetadata()
        {
            await using var command = new NpgsqlCommand("""
                SELECT s.slab_id, s.definition_revision_id, s.grid_id, s.business_date,
                       s.source_code::text, s.source_event_id, s.source_revision_id,
                       s.role, s.publication_state, s.observed_at::timestamptz, s.received_at::timestamptz,
                       s.corrects_slab_id, s.publication_order, k.known_from,
                       s.payload_format, s.payload_sha256
                FROM market_data.curve_grid_slabs s
                LEFT JOIN market_data.curve_grid_slab_knowledge_receipts k
                  ON (k.catalog_id, k.business_date, k.publication_order, k.publication_xid)
                   = (s.catalog_id, s.business_date, s.publication_order, s.publication_xid)
                WHERE s.catalog_id = $1 AND s.business_date = $2 AND s.slab_id = $3
                """, connection);
            command.Parameters.Add(new NpgsqlParameter { Value = catalog, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = businessDate, NpgsqlDbType = NpgsqlDbType.Date });
            command.Parameters.Add(new NpgsqlParameter { Value = slabId, NpgsqlDbType = NpgsqlDbType.Uuid });

            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            if (!await reader.ReadAsync(ct))
                return null;

            var id = reader.GetGuid(0);
            var defRev = reader.GetGuid(1);
            var gridId = reader.GetGuid(2);
            var day = reader.GetFieldValue<DateOnly>(3);
            var sourceCode = reader.GetString(4);
            var sourceEventId = reader.GetString(5);
            var sourceRevisionId = reader.GetString(6);
            var role = reader.GetString(7);
            var pubState = reader.GetString(8);
            var observedAt = reader.GetFieldValue<DateTimeOffset>(9);
            var receivedAt = reader.GetFieldValue<DateTimeOffset>(10);
            Guid? correctsSlabId = reader.IsDBNull(11) ? null : reader.GetGuid(11);
            var pubOrder = reader.GetInt64(12);
            DateTimeOffset? knownFrom = reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13);
            var payloadFormat = reader.GetString(14);
            var payloadSha256 = reader.GetFieldValue<byte[]>(15);

            if (knownFrom is not { } certifiedKnownFrom)
                return (null, null, gridId, role);

            var header = new CurveGridSlabHeader(
                id, defRev, gridId, day, sourceCode, sourceEventId, sourceRevisionId,
                role, pubState, observedAt, receivedAt, correctsSlabId, pubOrder,
                certifiedKnownFrom, payloadFormat, ImmutableCollectionsMarshal.AsImmutableArray(payloadSha256));
            return (header, certifiedKnownFrom, gridId, role);
        }

        var found = await FetchMetadata();
        if (found is null)
            return null;

        if (found.Value.KnownFrom is null)
        {
            // Never perform certification writes during a historical cutoff read; an uncertified slab
            // has no certified knowledge timestamp at or before an explicit historical cutoff.
            if (cutoff is not null)
                return null;
            var dbNow = await ReadDatabaseClock(connection, ct);
            _ = await ReadSlabHeadersInRange(connection, found.Value.GridId, businessDate, businessDate, found.Value.Role, dbNow, ct);
            found = await FetchMetadata();
            if (found is null || found.Value.Header is null || found.Value.KnownFrom is null)
                return null;
        }

        if (cutoff is { } cut && found.Value.KnownFrom.Value > cut.ToUniversalTime())
            return null;

        var header = found.Value.Header!;
        if (header.PayloadFormat != CurveGridSlabCodec.PayloadFormat)
            throw new MarketDataException("curve_grid_slab_format",
                $"Unsupported curve grid slab payload format '{header.PayloadFormat}'.");

        var grid = await ReadGrid(connection, header.GridId, ct);
        if (grid is null)
            return null;

        // Step 2: Fetch s.payload exactly once by partitioned primary key after all visibility checks succeed.
        await using var payloadCmd = new NpgsqlCommand("""
            SELECT s.payload
            FROM market_data.curve_grid_slabs s
            WHERE s.catalog_id = $1 AND s.business_date = $2 AND s.slab_id = $3
            """, connection);
        payloadCmd.Parameters.Add(new NpgsqlParameter { Value = catalog, NpgsqlDbType = NpgsqlDbType.Uuid });
        payloadCmd.Parameters.Add(new NpgsqlParameter { Value = businessDate, NpgsqlDbType = NpgsqlDbType.Date });
        payloadCmd.Parameters.Add(new NpgsqlParameter { Value = slabId, NpgsqlDbType = NpgsqlDbType.Uuid });

        await using var payloadReader = await payloadCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await payloadReader.ReadAsync(ct))
            return null;
        var payloadBytes = payloadReader.GetFieldValue<byte[]>(0);

        if (!includePoints)
        {
            var summary = CurveGridSlabCodec.InspectSummary(
                payloadBytes,
                grid.NodeCount,
                grid.TenorCount,
                grid.LayoutSha256.AsSpan(),
                header.PayloadSha256.AsSpan());
            return new CurveGridSlabSummaryRecord(header, summary, null);
        }

        var slab = CurveGridSlabCodec.Decode(
            payloadBytes,
            grid.NodeCount,
            grid.TenorCount,
            grid.LayoutSha256.AsSpan(),
            header.PayloadSha256.AsSpan());
        var fullSummary = new CurveGridSlabSummary(
            slab.NodeCount,
            slab.TenorCount,
            slab.QuotedCount,
            slab.GridHash,
            slab.PayloadSha256);
        return new CurveGridSlabSummaryRecord(header, fullSummary, slab);
    }

    public static async Task<DateTimeOffset> ReadDatabaseClock(NpgsqlConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        var value = await command.ExecuteScalarAsync(ct);
        return value is DateTimeOffset dto ? dto.ToUniversalTime() : ((DateTime)value!).ToUniversalTime();
    }

    public static async Task<int> EnsurePartitions(
        NpgsqlConnection connection,
        DateOnly fromMonth,
        DateOnly throughMonth,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand(
            "SELECT market_data.ensure_curve_grid_slab_partitions($1, $2)", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = fromMonth, NpgsqlDbType = NpgsqlDbType.Date });
        command.Parameters.Add(new NpgsqlParameter { Value = throughMonth, NpgsqlDbType = NpgsqlDbType.Date });
        var result = await command.ExecuteScalarAsync(ct);
        return result is int count ? count : Convert.ToInt32(result);
    }

    private static CurveGridSlab ValidateDecodedDimensions(CurveGridSlab slab, int expectedNodeCount, int expectedTenorCount)
    {
        if (slab.NodeCount != expectedNodeCount || slab.TenorCount != expectedTenorCount)
            throw new MarketDataException("curve_grid_slab_bounds",
                $"Curve grid slab dimensions ({slab.NodeCount} x {slab.TenorCount}) do not match expected ({expectedNodeCount} x {expectedTenorCount}).");
        return slab;
    }

    private static byte[] UnwrapByteArray(ReadOnlyMemory<byte> memory) =>
        MemoryMarshal.TryGetArray(memory, out var segment)
        && segment.Offset == 0
        && segment.Count == segment.Array!.Length
            ? segment.Array
            : memory.ToArray();

    private static CurveGridSlabHeader ReadHeader(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        reader.GetFieldValue<DateOnly>(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.GetString(8),
        reader.GetFieldValue<DateTimeOffset>(9),
        reader.GetFieldValue<DateTimeOffset>(10),
        reader.IsDBNull(11) ? null : reader.GetGuid(11),
        reader.GetInt64(12),
        reader.GetFieldValue<DateTimeOffset>(13),
        reader.GetString(14),
        ImmutableCollectionsMarshal.AsImmutableArray(reader.GetFieldValue<byte[]>(15)));
}
