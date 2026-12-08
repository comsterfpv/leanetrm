using OpenEtrm.MarketData;
using OpenEtrm.Shared.Temporal;

namespace OpenEtrm.Api;

public static class IsoFtrRoutes
{
    public static void MapIsoFtr(
        this RouteGroupBuilder api,
        PreviewDatabase database,
        CustomCurveOperation operation)
    {
        api.MapGet("/iso/ftr/catalog", (Func<HttpContext, Task<IResult>>)((HttpContext context) =>
            operation(context, "ReadMarketData",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input",
                    "snapshotId", "referenceCatalogId", "referenceRevisionId", "iso"),
                async (connection, pin, ct) =>
                {
                    var q = context.Request.Query;
                    var refCat = ParseOptionalGuid(SingleParam(q, "referenceCatalogId", "iso_ftr_input"), "iso_ftr_input");
                    var refRev = ParseOptionalGuid(SingleParam(q, "referenceRevisionId", "iso_ftr_input"), "iso_ftr_input");
                    return Results.Ok(await new IsoFtrStore(database).ReadCatalog(
                        connection, refCat, refRev, SingleParam(q, "iso", "iso_ftr_input"), pin, ct));
                })));

        api.MapPost("/iso/ftr/accounts/save", (HttpContext context, SaveIsoAccountRequest request) =>
            operation(context, "WriteMarketDefinitions", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrStore(database).SaveAccount(connection, request, ct));
                }));

        api.MapPost("/iso/ftr/account-mappings/save", (HttpContext context, SaveIsoAccountMappingRequest request) =>
            operation(context, "BookTrade", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrStore(database).SaveAccountMapping(connection, request, ct));
                }));

        api.MapPost("/iso/ftr/book", (HttpContext context, BookIsoFtrObligationRequest request) =>
            operation(context, "BookTrade", request.SnapshotId,
                async (connection, pin, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    var executedAt = pin.Frame?.At ?? IsoFtrStore.ParseTradeDateUtc(request.TradeDate);
                    return Results.Ok(await new IsoFtrStore(database).BookObligation(connection, request, executedAt, ct));
                },
                async (connection, ct) =>
                {
                    if (request.RequestId == Guid.Empty) return null;
                    var replayed = await new IsoFtrStore(database).CheckRequestReplay(
                        connection, "BookTrade", request.RequestId, "book_obligation",
                        IsoFtrStore.BuildBookCommandEnvelope(request), ct);
                    return replayed is { } hit ? Results.Ok(hit) : null;
                }));

        api.MapGet("/iso/ftr/trades/{tradeId:guid}", (HttpContext context, Guid tradeId) =>
            operation(context, "ReadTrades",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input", "snapshotId"),
                async (connection, pin, ct) =>
                {
                    var frame = await ResolveAndBindTradeRead(connection, database, pin, ct);
                    return Results.Ok(await new IsoFtrStore(database).ReadTradeDetail(connection, frame, tradeId, ct));
                }));

        api.MapPost("/iso/ftr/awards/import", (HttpContext context, ImportIsoFtrAwardsRequest request) =>
            operation(context, "ImportObservations", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrStore(database).ImportAwardBatch(connection, request, ct));
                }));

        api.MapGet("/iso/ftr/awards", (Func<HttpContext, Task<IResult>>)((HttpContext context) =>
            operation(context, "ReadTrades",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input", "snapshotId", "iso", "auctionId"),
                async (connection, _, ct) =>
                {
                    var q = context.Request.Query;
                    var auctionId = ParseOptionalGuid(SingleParam(q, "auctionId", "iso_ftr_input"), "iso_ftr_input");
                    return Results.Ok(await new IsoFtrStore(database).ReadAwardBatches(
                        connection, SingleParam(q, "iso", "iso_ftr_input"), auctionId, ct));
                })));

        api.MapPost("/iso/ftr/awards/book", (HttpContext context, BookStagedIsoFtrAwardsRequest request) =>
            operation(context, "BookTrade", request.SnapshotId,
                async (connection, pin, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    var executedAt = pin.Frame?.At ?? IsoFtrStore.ParseTradeDateUtc(request.TradeDate);
                    return Results.Ok(await new IsoFtrStore(database).BookStagedAwards(connection, request, executedAt, ct));
                },
                async (connection, ct) =>
                {
                    if (request.RequestId == Guid.Empty) return null;
                    var replayed = await new IsoFtrStore(database).CheckRequestReplay(
                        connection, "BookTrade", request.RequestId, "book_staged_awards",
                        IsoFtrStore.BuildBookAwardsCommandEnvelope(request), ct);
                    return replayed is { } hit ? Results.Ok(hit) : null;
                }));

        api.MapPost("/iso/ftr/funding-factors/record", (HttpContext context, RecordIsoFtrFundingFactorsRequest request) =>
            operation(context, "ImportObservations", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrStore(database).RecordFundingFactors(connection, request, ct));
                }));

        api.MapPost("/iso/ftr/funding/determine", (HttpContext context, DetermineIsoFtrAccountHourFundingRequest request) =>
            operation(context, "AmendTrade", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrStore(database).DetermineAccountHourFunding(connection, request, ct));
                }));

        api.MapPost("/iso/ftr/excess-allocations/record", (HttpContext context, RecordIsoFtrExcessAllocationRequest request) =>
            operation(context, "AmendTrade", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrStore(database).RecordExcessAllocation(connection, request, ct));
                }));

        api.MapPost("/iso/ftr/payments/record", (HttpContext context, RecordIsoFtrPaymentRequest request) =>
            operation(context, "AmendTrade", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrStore(database).RecordPayment(connection, request, ct));
                }));

        api.MapGet("/iso/ftr/funding", (Func<HttpContext, Task<IResult>>)((HttpContext context) =>
            operation(context, "ReadTrades",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input", "snapshotId", "isoAccountId", "iso"),
                async (connection, _, ct) =>
                {
                    var q = context.Request.Query;
                    var accountId = ParseOptionalGuid(SingleParam(q, "isoAccountId", "iso_ftr_input"), "iso_ftr_input");
                    return Results.Ok(await new IsoFtrStore(database).ReadFunding(
                        connection, accountId, SingleParam(q, "iso", "iso_ftr_input"), ct));
                })));
    }

    private static async Task<InputFrame?> ResolveAndBindTradeRead(
        Npgsql.NpgsqlConnection connection,
        PreviewDatabase database,
        PinnedContext? pin,
        CancellationToken ct)
    {
        var catalog = database.Manifest.CatalogId;
        if (pin?.Context is { } historicalCtx)
        {
            await PinnedContext.BindExact(connection, catalog, historicalCtx, ct);
            if (pin.CalculationFrame is { ContextId: not null } calc)
            {
                await TradingContext.Bind(connection, catalog, calc, historicalCtx, ct);
                return calc;
            }
            var endOfDay = UserTime.EndOfDay(PublishedSchedules.ContextDate(historicalCtx), "UTC");
            await TradingContext.Bind(connection, catalog, historicalCtx, endOfDay, ct);
            return null;
        }
        if (pin?.Frame is not { } frame)
            return null;

        var captured = (await new KnowledgeResolver(catalog).Capture(
            connection,
            new ContextCaptureRequest(frame.BusinessDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), null, "current"),
            ct)).Context;
        var boundFrame = frame with { ContextId = captured.ContextId };
        await PinnedContext.BindExact(connection, catalog, captured, ct);
        await TradingContext.Bind(connection, catalog, boundFrame, captured, ct);
        return boundFrame;
    }

    private static Guid? SnapshotWithAllowedKeys(IQueryCollection query, string code, params string[] allowedKeys)
    {
        var allowed = new HashSet<string>(allowedKeys, StringComparer.Ordinal);
        foreach (var key in query.Keys)
        {
            if (!allowed.Contains(key))
                throw new MarketDataException(code, $"Unsupported query parameter '{key}'.");
            if (query[key].Count > 1)
                throw new MarketDataException(code, $"Query parameter '{key}' must appear at most once.");
        }
        return ContextVersions.SnapshotId(query);
    }

    private static string? SingleParam(IQueryCollection query, string name, string code)
    {
        if (!query.TryGetValue(name, out var values) || values.Count == 0) return null;
        if (values.Count > 1) throw new MarketDataException(code, $"Query parameter '{name}' must appear at most once.");
        var s = values[0]?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static Guid? ParseOptionalGuid(string? value, string code)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Guid.TryParse(value, out var parsed) || parsed == Guid.Empty)
            throw new MarketDataException(code, $"Invalid UUID parameter '{value}'.");
        return parsed;
    }
}
