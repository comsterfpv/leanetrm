using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using OpenEtrm.MarketData;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.Api;

internal sealed record FxTradePosition(JsonElement Head, JsonElement Book)
{
    internal Guid Trade => Head.Id("trade_id");
    internal Guid InstrumentId => Head.Id("instrument_id");
    internal Guid Binding => Head.Id("binding_id");
    internal string Kind => Head.Text("instrument_kind");
    internal ReferenceRevision Reference => new(Head.Id("reference_catalog_id"), Head.Id("reference_revision_id"));
    internal string BaseCurrencyCode => Head.Text("base_currency_code");
    internal string BaseCurrencyLabel => Head.Text("base_currency_label");
    internal string QuoteCurrencyCode => Head.Text("quote_currency_code");
    internal string QuoteCurrencyLabel => Head.Text("quote_currency_label");
    internal string ValuationCurrencyCode => Head.Text("valuation_currency_code");
    internal string ValuationCurrencyLabel => Head.Text("valuation_currency_label");
    internal ReferenceKey BaseCurrency => new(Reference, BaseCurrencyCode);
    internal ReferenceKey QuoteCurrency => new(Reference, QuoteCurrencyCode);
    internal ReferenceKey ValuationCurrency => new(Reference, ValuationCurrencyCode);
    internal string ValuationPolicy => Head.Text("valuation_policy");
    internal string NearValueDate => Head.Text("near_value_date");
    internal ExactDecimal NearRate => ExactDecimal.Parse(Head.Text("near_rate"));
    internal string? FarValueDate => Head.OptionalText("far_value_date");
    internal ExactDecimal? FarRate => Head.OptionalText("far_rate") is { } f ? ExactDecimal.Parse(f) : null;
    internal ExactDecimal SignedBaseNotional => ExactDecimal.Parse(Head.Text("signed_base_notional"));
    internal ExactDecimal? FarBaseNotional => Head.OptionalText("far_base_notional") is { } f ? ExactDecimal.Parse(f) : null;
    internal ExactRatio? FarBaseRatio =>
        Head.OptionalText("far_base_ratio_num") is { } n && Head.OptionalText("far_base_ratio_den") is { } d
            ? new ExactRatio(BigInteger.Parse(n, CultureInfo.InvariantCulture), BigInteger.Parse(d, CultureInfo.InvariantCulture))
            : null;
    internal bool Discounting => Head.GetProperty("discounting").GetBoolean();
    internal string PairLabel => $"{BaseCurrencyLabel}/{QuoteCurrencyLabel}";
    internal string DeliveryFrom => NearValueDate;
    internal string DeliveryTo => DateOnly.ParseExact(FarValueDate ?? NearValueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture)
        .AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal string MarketLabel => Kind == FxTradePositions.SwapType
        ? $"{PairLabel} FX Swap · {NearValueDate} / {FarValueDate}"
        : $"{PairLabel} FX Forward · {NearValueDate}";
    internal string DirectionLabel => SignedBaseNotional.CompareTo(default) >= 0 ? "buy" : "sell";
    internal string Measure => Kind == FxTradePositions.SwapType ? FxTradePositions.SwapMeasure : FxTradePositions.ForwardMeasure;
    internal string MeasureLabel => Kind == FxTradePositions.SwapType ? "FX swap PV" : "FX forward PV";

    internal TradePositionFact Fact() => new(
        Trade, Binding, int.Parse(Head.Text("revision"), CultureInfo.InvariantCulture),
        TradingReference.Trade(Head), Book.Id("id"), Book.Text("name"),
        Kind, MarketLabel, DeliveryFrom, DeliveryTo, SignedBaseNotional.ToString(), BaseCurrencyLabel);

    internal JsonObject Holding() => JsonSerializer.SerializeToNode(new
    {
        booking = new
        {
            tradeDate = Head.Text("trade_date"),
            legalEntityId = Head.Id("legal_entity_id"),
            legalEntityRevision = int.Parse(Head.Text("legal_entity_revision"), CultureInfo.InvariantCulture),
            legalEntity = Head.Text("legal_entity"),
            counterpartyId = Head.Id("counterparty_id"),
            counterpartyRevision = int.Parse(Head.Text("counterparty_revision"), CultureInfo.InvariantCulture),
            counterparty = Head.Text("counterparty")
        },
        traderId = Head.Id("booker_id"),
        trader = Head.Text("booker_name"),
        traderCode = Head.Text("booker_login"),
        memo = (string?)null,
        tradeId = Trade,
        bindingId = Binding,
        instrumentId = InstrumentId,
        revision = Head.Text("revision"),
        tradeReference = TradingReference.Trade(Head),
        instrumentReference = TradingReference.Instrument(Head),
        bookId = Book.Id("id"),
        book = Book.Text("name"),
        portfolioId = Book.Id("portfolio_id"),
        portfolio = Book.Text("portfolio"),
        instrumentType = Kind,
        contractIdentityKind = Kind,
        contractId = InstrumentId,
        definitionRevisionId = (Guid?)null,
        curve = PairLabel,
        projectionCurves = Array.Empty<string>(),
        marketKey = PairLabel,
        marketLabel = MarketLabel,
        commodity = new { code = "fx", name = "Foreign exchange" },
        baseCurrency = BaseCurrencyLabel,
        baseCurrencyCode = BaseCurrencyCode,
        quoteCurrency = QuoteCurrencyLabel,
        quoteCurrencyCode = QuoteCurrencyCode,
        valuationCurrency = ValuationCurrencyLabel,
        valuationCurrencyCode = ValuationCurrencyCode,
        valuationPolicy = ValuationPolicy,
        nearValueDate = NearValueDate,
        nearRate = NearRate.ToString(),
        farValueDate = FarValueDate,
        farRate = FarRate?.ToString(),
        farBaseNotional = FarBaseNotional?.ToString(),
        discounting = Discounting,
        deliveryFrom = DeliveryFrom,
        deliveryTo = DeliveryTo,
        lots = (string?)null,
        quantity = SignedBaseNotional.ToString(),
        unit = BaseCurrencyLabel,
        quantitySpecification = BaseCurrency,
        currency = ValuationCurrencyLabel,
        currencyReference = ValuationCurrency,
        priceNavigation = false,
        quoteMultiplier = "1",
        direction = DirectionLabel,
        executedAt = Head.Text("executed_at"),
        bookingFacts = new { implementation = Head.Text("booking_implementation"), labelCapturedAt = Head.Text("label_captured_at") },
        executionPrice = (string?)null,
        fixedPrice = (string?)null,
        mark = (string?)null,
        markMinusPrice = (string?)null,
        executionPnl = (string?)null,
        settlement = "unprocessed",
        measure = Measure,
        measureLabel = MeasureLabel,
        quantityPolicy = "linear_base_notional_v1",
        presentValue = (string?)null,
        unavailableReason = (string?)null
    }, TradingBlotter.Json)!.AsObject();
}

internal static class FxTradePositions
{
    internal const string ForwardType = "fx_forward";
    internal const string SwapType = "fx_swap";
    internal const string ForwardMeasure = "fx_forward_present_value";
    internal const string SwapMeasure = "fx_swap_present_value";

    internal static bool IsFxType(string? type) => type is ForwardType or SwapType;

    private static MarketDataException Missing() => new("position_facts", "Every FX hedge position needs exact currency, rate, date, party and booking metadata.");

    internal static async Task<ImmutableArray<FxTradePosition>> Read(
        NpgsqlConnection connection,
        PreviewManifest manifest,
        ImmutableArray<Guid> bookIds,
        ImmutableArray<Guid> portfolioIds,
        CancellationToken ct,
        TradePositionSelection? position = null,
        Guid? trade = null,
        ImmutableHashSet<Guid>? trades = null)
    {
        var books = await BookScope.Read(connection, manifest.CatalogId, ct);
        var selectedTrade = position?.TradeId ?? trade;
        if (selectedTrade is { } required && trades is not null && !trades.Contains(required))
            throw TradePositionSelection.Unavailable();
        var scope = selectedTrade is { } one ? ImmutableHashSet.Create(one) : trades;
        var inventory = await PreviewDatabase.Rows(
            connection,
            "SELECT value::text FROM jsonb_array_elements(security.fx_trade_position_scope($1,$2::uuid[],$3::uuid[],$4::uuid[]))",
            [manifest.CatalogId, bookIds.ToArray(), portfolioIds.ToArray(), (object?)scope?.ToArray() ?? DBNull.Value],
            ct);
        var selected = BookScope.Select(books, bookIds, portfolioIds).ToImmutableDictionary(b => b.Id("id"));
        if (selected.IsEmpty) return [];
        ImmutableArray<JsonElement> rows = inventory.IsEmpty
            ? []
            : await PreviewDatabase.Rows(
                connection,
                "SELECT value::text FROM jsonb_array_elements(security.read_fx_trade_positions($1,$2::uuid[],$3::uuid[],$4::uuid[]))",
                [manifest.CatalogId, bookIds.ToArray(), portfolioIds.ToArray(), (object?)scope?.ToArray() ?? DBNull.Value],
                ct);
        var heads = rows.Select(r => r.GetProperty("head")).ToImmutableArray();
        RequireInventory(inventory, heads);
        if (position is not null) position.Require(heads);
        return rows.Select(row => new FxTradePosition(row.GetProperty("head"), selected[row.GetProperty("head").Id("book_id")])).ToImmutableArray();
    }

    private static void RequireInventory(ImmutableArray<JsonElement> expected, ImmutableArray<JsonElement> actual)
    {
        static (Guid Trade, Guid Binding, int Revision, Guid Book, Guid Instrument, Guid RefCatalog, Guid RefRevision, int Reference) Key(JsonElement row) => (
            row.Id("trade_id"),
            row.Id("binding_id"),
            int.Parse(row.Text("revision"), CultureInfo.InvariantCulture),
            row.Id("book_id"),
            row.Id("instrument_id"),
            row.Id("reference_catalog_id"),
            row.Id("reference_revision_id"),
            int.Parse(row.Text("trade_reference"), CultureInfo.InvariantCulture));
        if (expected.Select(Key).Distinct().Count() != expected.Length
            || actual.Select(Key).Distinct().Count() != actual.Length
            || !expected.Select(Key).ToHashSet().SetEquals(actual.Select(Key)))
            throw Missing();
    }
}
