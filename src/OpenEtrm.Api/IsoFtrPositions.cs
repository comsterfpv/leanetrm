using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

internal sealed record IsoFtrPosition(
    JsonElement Head,
    JsonElement Book,
    JsonElement Instrument,
    JsonElement Members,
    JsonElement Account,
    JsonElement Payments)
{
    internal Guid Trade => Head.Id("trade_id");
    internal Guid InstrumentId => Head.Id("instrument_id");
    internal Guid Binding => Head.Id("binding_id");
    internal Guid Definition => Head.Id("definition_revision_id");
    internal string IsoMarketCode => Instrument.Text("iso_market_code");
    internal string IsoMarketName => Instrument.Text("iso_market_name");
    internal string SourceNodeCode => Instrument.Text("source_node_code");
    internal string SinkNodeCode => Instrument.Text("sink_node_code");
    internal string TouClassCode => Instrument.Text("tou_class_code");
    internal string TouClassDisplayName => Instrument.OptionalText("tou_class_display_name") ?? TouClassCode;
    internal string ValuationPolicy => Instrument.Text("valuation_policy");
    internal string AcquisitionKind => Head.Text("acquisition_kind");
    internal string? EntitlementSettlementBasis => Head.OptionalText("entitlement_settlement_basis");
    internal string From => Instrument.Text("delivery_from");
    internal string To => Instrument.Text("delivery_to");
    internal ReferenceRevision Reference => new(Instrument.Id("iso_reference_catalog_id"), Instrument.Id("iso_reference_revision_id"));
    internal ReferenceKey PowerQuantity => new(Reference, Instrument.Text("power_quantity_code"));
    internal ReferenceKey Currency => new(Reference, Instrument.Text("currency_code"));
    internal ExactDecimal MwQuantity => ExactDecimal.Parse(Head.Text("mw_quantity"));
    internal string MarketKey => $"{IsoMarketCode}:{SourceNodeCode}->{SinkNodeCode}:{TouClassCode}";
    internal string MarketLabel => $"{IsoMarketName} · {SourceNodeCode} → {SinkNodeCode} ({TouClassDisplayName})";

    internal TradePositionFact Fact() => new(
        Trade, Binding, int.Parse(Head.Text("revision"), CultureInfo.InvariantCulture),
        TradingReference.Trade(Head), Book.Id("id"), Book.Text("name"),
        IsoFtrPositions.Type, MarketLabel, From, To, MwQuantity.ToString(), Instrument.Text("power_unit"));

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
            counterparty = Head.Text("counterparty"),
        },
        traderId = Head.Id("booker_id"),
        trader = Head.Text("booker_name"),
        traderCode = Head.Text("booker_login"),
        memo = Head.OptionalText("memo"),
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
        instrumentType = IsoFtrPositions.Type,
        contractIdentityKind = "iso_ftr_obligation",
        contractId = InstrumentId,
        definitionRevisionId = Definition,
        curve = MarketKey,
        projectionCurves = ProjectionCurves(),
        marketKey = MarketKey,
        marketLabel = MarketLabel,
        commodity = new { code = Instrument.Text("commodity_code"), name = Instrument.Text("commodity_name") },
        isoMarketCode = IsoMarketCode,
        isoMarketName = IsoMarketName,
        sourceNodeCode = SourceNodeCode,
        sinkNodeCode = SinkNodeCode,
        touClassCode = TouClassCode,
        touClassDisplayName = TouClassDisplayName,
        valuationPolicy = ValuationPolicy,
        billingSchedulePolicy = Instrument.Text("billing_schedule_policy"),
        priceUnitBasis = Instrument.Text("price_unit_basis"),
        acquisitionKind = AcquisitionKind,
        entitlementSettlementBasis = EntitlementSettlementBasis,
        isoAccount = Account.Text("external_account_id"),
        deliveryFrom = From,
        deliveryTo = To,
        lots = (string?)null,
        quantity = MwQuantity.ToString(),
        unit = Instrument.Text("power_unit"),
        quantitySpecification = PowerQuantity,
        currency = Instrument.Text("currency"),
        currencyReference = Currency,
        priceUnitReference = new { currency = Currency, quantity = PowerQuantity, multiplier = "1" },
        priceUnitLabel = PreviewData.PriceUnitLabel(Instrument.Text("currency"), Instrument.Text("power_unit"), "1"),
        quoteMultiplier = "1",
        direction = MwQuantity.CompareTo(default) >= 0 ? "buy" : "sell",
        executedAt = Head.Text("executed_at"),
        bookingFacts = new { implementation = Head.Text("booking_implementation"), labelCapturedAt = Head.Text("label_captured_at") },
        executionPrice = (string?)null,
        acquisitionPrice = Instrument.Text("acquisition_price"),
        fixedPrice = Instrument.Text("total_per_mw_price"),
        mark = (string?)null,
        markMinusPrice = (string?)null,
        executionPnl = (string?)null,
        settlement = "unprocessed",
        measure = IsoFtrPositions.Measure,
        measureLabel = IsoFtrPositions.MeasureLabel,
        quantityPolicy = "linear_iso_ftr_mw_v1",
        presentValue = (string?)null,
        targetAllocationPv = (string?)null,
        acquisitionCostPv = (string?)null,
        settledHours = (int?)null,
        unsettledHours = (int?)null,
        totalHours = (int?)null,
        unavailableReason = (string?)null,
    }, TradingBlotter.Json)!.AsObject();

    private string[] ProjectionCurves()
    {
        var list = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in Members.EnumerateArray())
        {
            var terms = member.GetProperty("terms");
            if (terms.TryGetProperty("periods", out var periods) && periods.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in periods.EnumerateArray())
                {
                    if (p.TryGetProperty("curveCode", out var cc) && cc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cc.GetString()))
                        list.Add(cc.GetString()!);
                }
            }
        }
        return [..list.Order(StringComparer.Ordinal)];
    }
}

internal static class IsoFtrPositions
{
    internal const string Type = "iso_ftr_obligation";
    internal const string Measure = "iso_ftr_contractual_present_value";
    internal const string MeasureLabel = "ISO FTR contractual PV";

    private static MarketDataException Missing() => new("position_facts",
        "Every ISO FTR obligation position needs exact market, node, TOU, party, account, and booking metadata.");

    internal static async Task<ImmutableArray<IsoFtrPosition>> Read(
        NpgsqlConnection connection,
        PreviewManifest manifest,
        ImmutableArray<Guid> bookIds,
        ImmutableArray<Guid> portfolioIds,
        CancellationToken ct,
        TradePositionSelection? position = null,
        Guid? trade = null,
        ImmutableHashSet<Guid>? trades = null)
    {
        var selectedTrade = position?.TradeId ?? trade;
        if (selectedTrade is { } required && trades is not null && !trades.Contains(required))
            throw TradePositionSelection.Unavailable();
        var scope = selectedTrade is { } one ? ImmutableHashSet.Create(one) : trades;

        var inventory = await PreviewDatabase.Rows(
            connection,
            "SELECT value::text FROM jsonb_array_elements(security.iso_ftr_position_scope($1,$2::uuid[],$3::uuid[],$4::uuid[]))",
            [manifest.CatalogId, bookIds.ToArray(), portfolioIds.ToArray(), (object?)scope?.ToArray() ?? DBNull.Value],
            ct);

        ImmutableArray<JsonElement> rows = inventory.IsEmpty
            ? []
            : await PreviewDatabase.Rows(
                connection,
                "SELECT value::text FROM jsonb_array_elements(security.read_iso_ftr_positions($1,$2::uuid[],$3::uuid[],$4::uuid[]))",
                [manifest.CatalogId, bookIds.ToArray(), portfolioIds.ToArray(), (object?)scope?.ToArray() ?? DBNull.Value],
                ct);

        var heads = rows.Select(r => r.GetProperty("head")).ToImmutableArray();
        PositionInventory.Require(inventory, heads, Missing);
        if (position is not null) position.Require(heads);

        var result = rows.Select(row => new IsoFtrPosition(
            row.GetProperty("head"),
            row.GetProperty("book"),
            row.GetProperty("instrument"),
            row.GetProperty("members"),
            row.GetProperty("account"),
            row.GetProperty("payments"))).ToImmutableArray();

        foreach (var item in result)
            AsyncReadVisibility.Bundle(manifest with
            {
                RevisionId = item.Definition,
                ReferenceCatalogId = item.Reference.CatalogId,
                ReferenceRevisionId = item.Reference.RevisionId,
            });
        return result;
    }
}
