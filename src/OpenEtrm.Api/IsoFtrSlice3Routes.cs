using OpenEtrm.MarketData;
using OpenEtrm.Shared.Temporal;

namespace OpenEtrm.Api;

public static class IsoFtrSlice3Routes
{
    public static void MapIsoFtrSlice3(
        this RouteGroupBuilder api,
        PreviewDatabase database,
        CustomCurveOperation operation,
        MarginTradingOperation marginTradingOp)
    {
        api.MapPost("/iso/ftr/options/book", (HttpContext context, BookIsoFtrOptionRequest request) =>
            operation(context, "BookTrade", request.SnapshotId,
                async (connection, pin, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    var executedAt = pin.Frame?.At ?? IsoFtrStore.ParseTradeDateUtc(request.TradeDate);
                    return Results.Ok(await new IsoFtrSlice3Store(database).BookOption(connection, request, executedAt, ct));
                },
                async (connection, ct) =>
                {
                    if (request.RequestId == Guid.Empty) return null;
                    var replayed = await new IsoFtrSlice3Store(database).CheckRequestReplay(
                        connection, "BookTrade", request.RequestId, "book_option",
                        IsoFtrSlice3Store.BuildBookOptionEnvelope(request), ct);
                    return replayed is { } hit ? Results.Ok(hit) : null;
                }));

        api.MapGet("/iso/ftr/options/trades/{tradeId:guid}", (HttpContext context, Guid tradeId) =>
            operation(context, "ReadTrades",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input", "snapshotId"),
                async (connection, pin, ct) =>
                {
                    var frame = await ResolveAndBindTradeRead(connection, database, pin, ct);
                    return Results.Ok(await new IsoFtrSlice3Store(database).ReadOptionTradeDetail(connection, frame, tradeId, ct));
                }));

        api.MapPost("/iso/ftr/options/determinants/record", (HttpContext context, RecordIsoBillingDeterminantsRequest request) =>
            operation(context, "ImportObservations", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrSlice3Store(database).RecordBillingDeterminants(connection, request, ct));
                }));

        api.MapGet("/iso/ftr/options/determinants", (Func<HttpContext, Task<IResult>>)((HttpContext context) =>
            operation(context, "ReadTrades",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input", "snapshotId", "iso"),
                async (connection, _, ct) =>
                    Results.Ok(await new IsoFtrSlice3Store(database).ReadBillingDeterminants(
                        connection, SingleParam(context.Request.Query, "iso", "iso_ftr_input"), ct)))));

        api.MapPost("/iso/ftr/arrs/allocate", (HttpContext context, AllocateIsoArrRequest request) =>
            operation(context, "BookTrade", request.SnapshotId,
                async (connection, pin, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    var executedAt = pin.Frame?.At ?? IsoFtrStore.ParseTradeDateUtc(request.TradeDate);
                    return Results.Ok(await new IsoFtrSlice3Store(database).AllocateArr(connection, request, executedAt, ct));
                },
                async (connection, ct) =>
                {
                    if (request.RequestId == Guid.Empty) return null;
                    var replayed = await new IsoFtrSlice3Store(database).CheckRequestReplay(
                        connection, "BookTrade", request.RequestId, "allocate_arr",
                        IsoFtrSlice3Store.BuildAllocateArrEnvelope(request), ct);
                    return replayed is { } hit ? Results.Ok(hit) : null;
                }));

        api.MapGet("/iso/ftr/arrs", (Func<HttpContext, Task<IResult>>)((HttpContext context) =>
            operation(context, "ReadTrades",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input", "snapshotId", "iso", "tradeId"),
                async (connection, pin, ct) =>
                {
                    var q = context.Request.Query;
                    var frame = await ResolveAndBindTradeRead(connection, database, pin, ct);
                    var tradeId = ParseOptionalGuid(SingleParam(q, "tradeId", "iso_ftr_input"), "iso_ftr_input");
                    return Results.Ok(await new IsoFtrSlice3Store(database).ReadArrs(
                        connection, frame, SingleParam(q, "iso", "iso_ftr_input"), ct, tradeId));
                })));

        api.MapPost("/iso/ftr/arrs/convert", (HttpContext context, ConvertIsoArrToFtrRequest request) =>
            operation(context, "BookTrade", request.SnapshotId,
                async (connection, pin, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    var executedAt = pin.Frame?.At ?? IsoFtrStore.ParseTradeDateUtc(request.TradeDate);
                    return Results.Ok(await new IsoFtrSlice3Store(database).ConvertArrToFtr(connection, request, executedAt, ct));
                },
                async (connection, ct) =>
                {
                    if (request.RequestId == Guid.Empty) return null;
                    var replayed = await new IsoFtrSlice3Store(database).CheckRequestReplay(
                        connection, "BookTrade", request.RequestId, "convert_arr_to_ftr",
                        IsoFtrSlice3Store.BuildConvertArrEnvelope(request), ct);
                    return replayed is { } hit ? Results.Ok(hit) : null;
                }));

        api.MapPost("/iso/ftr/bids/save", (HttpContext context, SaveIsoAuctionBidPortfolioRequest request) =>
            operation(context, "BookTrade", null,
                async (connection, _, ct) =>
                {
                    context.Items["iso_write_attempted"] = true;
                    return Results.Ok(await new IsoFtrSlice3Store(database).SaveBidPortfolio(connection, request, ct));
                }));

        api.MapGet("/iso/ftr/bids", (Func<HttpContext, Task<IResult>>)((HttpContext context) =>
            operation(context, "ReadTrades",
                SnapshotWithAllowedKeys(context.Request.Query, "iso_ftr_input", "snapshotId", "iso", "auctionId"),
                async (connection, _, ct) =>
                {
                    var q = context.Request.Query;
                    var auctionId = ParseOptionalGuid(SingleParam(q, "auctionId", "iso_ftr_input"), "iso_ftr_input");
                    return Results.Ok(await new IsoFtrSlice3Store(database).ReadBidPortfoliosWithReconciliation(
                        connection, SingleParam(q, "iso", "iso_ftr_input"), auctionId, ct));
                })));

        api.MapPost("/iso/ftr/credit/evaluate", (HttpContext context, EvaluateIsoFtrCreditRequest request) =>
        {
            if (request?.Context is null)
                throw new MarketDataException("iso_credit_parameters", "Supply an explicit trading read context.");
            return marginTradingOp(context, request.Context, async (connection, _, frame, view, ct) =>
                await new IsoFtrSlice3Store(database).EvaluateIsoFtrCredit(
                    connection, frame, PinnedContext.Exact(view.Context), request, ct),
                requireScenario: true);
        });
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
