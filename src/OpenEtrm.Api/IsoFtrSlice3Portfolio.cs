using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Npgsql;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Iso;
using OpenEtrm.MarketData.Iso.Ftr;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.Api;

internal sealed record IsoFtrOptionPortfolioInput(
    PreviewData Data,
    InputFrame Frame,
    MarketSnapshot Snapshot,
    ValuationPortfolio Portfolio,
    ImmutableArray<PortfolioPositionEvidence> Evidence,
    ImmutableDictionary<Guid, IsoTransmissionRightInstrument> Instruments);

internal sealed record IsoFtrOptionValuationSummary(
    ExactMoney TargetAllocationPv,
    ExactMoney AcquisitionCostPv,
    ExactMoney NetPresentValue,
    ExactMoney DeratingAdjustment,
    int SettledHours,
    int UnsettledHours,
    int TotalHours);

internal sealed record IsoArrPortfolioInput(
    PreviewData Data,
    InputFrame Frame,
    MarketSnapshot Snapshot,
    ValuationPortfolio Portfolio,
    ImmutableArray<PortfolioPositionEvidence> Evidence,
    ImmutableDictionary<Guid, IsoArrInstrument> Instruments);

internal sealed record IsoArrValuationSummary(
    ExactMoney NetPresentValue,
    int EligibleHours);

internal static class IsoFtrSlice3Portfolio
{
    private static readonly SideCalendarPolicy NeutralCalendars = new(
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        SideCalendarPolicy.Implementation);

    internal static async Task<ImmutableArray<IsoFtrOptionPortfolioInput>> PrepareOptions(
        NpgsqlConnection connection,
        PreviewDatabase database,
        InputFrame frame,
        ImmutableArray<IsoFtrOptionPosition> positions,
        ImmutableArray<(PreviewData Data, InputFrame Frame)> supplied,
        bool requirePinnedSources,
        CancellationToken ct)
    {
        if (positions.IsDefault || supplied.IsDefault || frame.ContextId is not { } contextId)
            throw Invalid("Select exact ISO FTR option holdings and admitted sources under a certified context.");
        if (positions.IsEmpty) return [];

        var context = PinnedContext.Exact((await new KnowledgeResolver(database.Manifest.CatalogId).Read(connection, contextId, ct)).Context);
        var knownAt = SchedulePreview.ParseAt(context.KnownAt);
        var topologyStore = new IsoTopologyStore(database);
        var result = ImmutableArray.CreateBuilder<IsoFtrOptionPortfolioInput>();

        foreach (var group in positions.GroupBy(p => p.Definition).OrderBy(g => g.Key))
        {
            var exact = await MarketInputSelection.ExactSource(database, connection, group.Key, ct);
            var source = await MarketInputSelection.Resolve(
                database, connection, frame, exact,
                supplied, requirePinnedSources, ct);
            MarketInputSelection.Require(source, frame, exact);
            var snapshot = MarketSnapshotBinding.Bind(source.Data.Snapshot(source.Frame), contextId, knownAt);

            var identities = new InstrumentIdentityMap(database.Manifest.CatalogId);
            var sideIdentities = new Dictionary<Guid, (DefinitionIdentity Economics, DefinitionIdentity? Binding, string? Schedule)>();
            var instruments = new Dictionary<Guid, IsoTransmissionRightInstrument>();
            var marketCache = new Dictionary<(Guid RefCat, Guid RefRev, string Iso, DateOnly From, DateOnly To), (IsoMarketContract Contract, PowerClock Clock, DateOnly[] Holidays)>();
            var trades = ImmutableArray.CreateBuilder<Trade>();
            var evidence = ImmutableArray.CreateBuilder<PortfolioPositionEvidence>();

            foreach (var position in group)
            {
                if (!instruments.TryGetValue(position.InstrumentId, out var instrument))
                {
                    instrument = await HydrateOptionInstrument(
                        connection, database, topologyStore, position, snapshot, marketCache, ct);
                    foreach (var side in instrument.Sides.Select(m => m.Side))
                    {
                        var sideKey = (DefinitionIdentity.For(side), side.PricingBindingIdentity, side.RetainedSchedule?.Manifest);
                        if (sideIdentities.TryGetValue(side.Id, out var priorSide) && priorSide != sideKey)
                            throw new MarketDataException("side_identity",
                                "An exact ISO FTR option Side identity cannot reinterpret its immutable economics.");
                        sideIdentities[side.Id] = sideKey;
                    }
                    instrument = identities.Retain(instrument);
                    instruments.Add(position.InstrumentId, instrument);
                }

                var quantity = new Quantity(position.MwQuantity, position.PowerQuantity);
                var book = position.Book.Id("id");
                trades.Add(new Trade(position.Trade, book, [new TradeInstrument(position.Binding, instrument, quantity)]));
                evidence.Add(new(
                    position.Trade,
                    int.Parse(position.Head.Text("revision"), CultureInfo.InvariantCulture),
                    position.Binding,
                    position.InstrumentId,
                    position.InstrumentId,
                    book,
                    IsoFtrOptionPositions.Measure,
                    group.Key,
                    int.Parse(position.Head.Text("publication_order"), CultureInfo.InvariantCulture),
                    quantity)
                {
                    TradeReference = TradingReference.Trade(position.Head),
                    InstrumentReference = TradingReference.Instrument(position.Head),
                    InstrumentType = IsoFtrOptionPositions.Type,
                });
            }

            var setup = new ValuationSetup(
                ValuationMeasure.PresentValue,
                ImmutableDictionary<Guid, FuturesMarketBinding>.Empty,
                new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
            var portfolio = ValuationPortfolio.FromTrades(trades.ToImmutable(), setup);
            result.Add(new(source.Data, source.Frame, snapshot, portfolio, evidence.ToImmutable(), instruments.ToImmutableDictionary()));
        }

        return result.ToImmutable();
    }

    internal static async Task<ImmutableDictionary<(Guid TradeId, Guid BindingId), IsoFtrOptionValuationSummary>> EvaluateOptionDetails(
        NpgsqlConnection connection,
        PreviewDatabase database,
        InputFrame frame,
        ImmutableArray<IsoFtrOptionPosition> positions,
        CancellationToken ct)
    {
        var groups = await PrepareOptions(connection, database, frame, positions, [], false, ct);
        var values = ImmutableDictionary.CreateBuilder<(Guid TradeId, Guid BindingId), IsoFtrOptionValuationSummary>();
        if (groups.IsEmpty) return values.ToImmutable();

        var context = PinnedContext.Exact((await new KnowledgeResolver(database.Manifest.CatalogId).Read(connection, frame.ContextId!.Value, ct)).Context);
        var posByKey = positions.ToDictionary(p => (p.Trade, p.Binding));

        foreach (var group in groups)
        {
            var dependencies = group.Portfolio.Declare(group.Snapshot).SelectMany(c => c.Dependencies).Distinct().ToImmutableArray();
            var market = await CustomCurves.PrepareMarket(
                connection, database, group.Data, group.Frame, group.Snapshot, context,
                group.Portfolio.Instruments, dependencies, CustomCurves.MarketPreparation.ValuationDependencies, ct, activePrices: []);
            var prepared = RiskEngine.PrepareConnected(market.Valuation, market.Bindings, [group.Portfolio], market.Authority, ct);
            var run = RiskEngine.CalculateExact(prepared, [], RiskEngine.ExactNumericalPolicy, ct, RiskDetail.Holdings);

            foreach (var posVal in run.Groups.Single().BasePositions)
            {
                var pos = posByKey[(posVal.TradeId, posVal.BindingId)];
                var ftr = group.Instruments[pos.InstrumentId];
                var unitBreakdown = ftr.EvaluateConnectedBreakdown(market.Valuation, market.Bindings, market.Authority, null, ct);
                var mw = pos.MwQuantity;
                if (unitBreakdown.NetPresentValue.Scale(mw) != posVal.Value)
                    throw Invalid("ISO FTR option breakdown reconciliation failed against RiskEngine portfolio valuation.");
                var derating = unitBreakdown.Valuation.Sides
                    .Select(m => m.Value)
                    .OfType<IsoOptionSideValuation>()
                    .Single()
                    .TotalDeratingAdjustment
                    .Scale(mw);
                values.Add((posVal.TradeId, posVal.BindingId), new IsoFtrOptionValuationSummary(
                    unitBreakdown.TargetAllocationPv.Scale(mw),
                    unitBreakdown.AcquisitionCostPv.Scale(mw),
                    posVal.Value,
                    derating,
                    unitBreakdown.SettledHours,
                    unitBreakdown.UnsettledHours,
                    unitBreakdown.TotalHours));
            }
        }
        return values.ToImmutable();
    }

    internal static async Task<ImmutableArray<IsoArrPortfolioInput>> PrepareArrs(
        NpgsqlConnection connection,
        PreviewDatabase database,
        InputFrame frame,
        ImmutableArray<IsoArrPosition> positions,
        ImmutableArray<(PreviewData Data, InputFrame Frame)> supplied,
        bool requirePinnedSources,
        CancellationToken ct)
    {
        if (positions.IsDefault || supplied.IsDefault || frame.ContextId is not { } contextId)
            throw Invalid("Select exact ISO ARR holdings and admitted sources under a certified context.");
        var active = positions.Where(p => p.RemainingCashArrMw.CompareTo(default) > 0).ToImmutableArray();
        if (active.IsEmpty) return [];

        var context = PinnedContext.Exact((await new KnowledgeResolver(database.Manifest.CatalogId).Read(connection, contextId, ct)).Context);
        var knownAt = SchedulePreview.ParseAt(context.KnownAt);
        var topologyStore = new IsoTopologyStore(database);
        var result = ImmutableArray.CreateBuilder<IsoArrPortfolioInput>();

        foreach (var group in active.GroupBy(p => p.Definition).OrderBy(g => g.Key))
        {
            var exact = await MarketInputSelection.ExactSource(database, connection, group.Key, ct);
            var source = await MarketInputSelection.Resolve(
                database, connection, frame, exact,
                supplied, requirePinnedSources, ct);
            MarketInputSelection.Require(source, frame, exact);
            var snapshot = MarketSnapshotBinding.Bind(source.Data.Snapshot(source.Frame), contextId, knownAt);

            var identities = new InstrumentIdentityMap(database.Manifest.CatalogId);
            var instruments = new Dictionary<Guid, IsoArrInstrument>();
            var marketCache = new Dictionary<(Guid RefCat, Guid RefRev, string Iso, DateOnly From, DateOnly To), (IsoMarketContract Contract, PowerClock Clock, DateOnly[] Holidays)>();
            var trades = ImmutableArray.CreateBuilder<Trade>();
            var evidence = ImmutableArray.CreateBuilder<PortfolioPositionEvidence>();

            foreach (var position in group)
            {
                if (!instruments.TryGetValue(position.InstrumentId, out var instrument))
                {
                    instrument = await HydrateArrInstrument(
                        connection, database, topologyStore, position, snapshot, marketCache, ct);
                    instrument = identities.Retain(instrument);
                    instruments.Add(position.InstrumentId, instrument);
                }

                var quantity = new Quantity(position.RemainingCashArrMw, position.PowerQuantity);
                var book = position.Book.Id("id");
                trades.Add(new Trade(position.Trade, book, [new TradeInstrument(position.Binding, instrument, quantity)]));
                evidence.Add(new(
                    position.Trade,
                    int.Parse(position.Head.Text("revision"), CultureInfo.InvariantCulture),
                    position.Binding,
                    position.InstrumentId,
                    position.InstrumentId,
                    book,
                    IsoArrPositions.Measure,
                    group.Key,
                    int.Parse(position.Head.Text("publication_order"), CultureInfo.InvariantCulture),
                    quantity)
                {
                    TradeReference = TradingReference.Trade(position.Head),
                    InstrumentReference = TradingReference.Instrument(position.Head),
                    InstrumentType = IsoArrPositions.Type,
                });
            }

            var setup = new ValuationSetup(
                ValuationMeasure.PresentValue,
                ImmutableDictionary<Guid, FuturesMarketBinding>.Empty,
                new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
            var portfolio = ValuationPortfolio.FromTrades(trades.ToImmutable(), setup);
            result.Add(new(source.Data, source.Frame, snapshot, portfolio, evidence.ToImmutable(), instruments.ToImmutableDictionary()));
        }

        return result.ToImmutable();
    }

    internal static async Task<ImmutableDictionary<(Guid TradeId, Guid BindingId), IsoArrValuationSummary>> EvaluateArrDetails(
        NpgsqlConnection connection,
        PreviewDatabase database,
        InputFrame frame,
        ImmutableArray<IsoArrPosition> positions,
        CancellationToken ct)
    {
        var values = ImmutableDictionary.CreateBuilder<(Guid TradeId, Guid BindingId), IsoArrValuationSummary>();
        // Fully converted ARRs (RemainingCashArrMw == 0) have zero residual cash ARR value (converted MW live in FTR obligations)
        foreach (var zeroPos in positions.Where(p => p.RemainingCashArrMw.CompareTo(default) == 0))
            values.Add((zeroPos.Trade, zeroPos.Binding), new IsoArrValuationSummary(ExactMoney.Parse("0", zeroPos.Currency), 0));

        var groups = await PrepareArrs(connection, database, frame, positions, [], false, ct);
        if (groups.IsEmpty) return values.ToImmutable();

        var context = PinnedContext.Exact((await new KnowledgeResolver(database.Manifest.CatalogId).Read(connection, frame.ContextId!.Value, ct)).Context);
        var posByKey = positions.ToDictionary(p => (p.Trade, p.Binding));

        foreach (var group in groups)
        {
            var market = await CustomCurves.PrepareMarket(
                connection, database, group.Data, group.Frame, group.Snapshot, context,
                group.Portfolio.Instruments, [], CustomCurves.MarketPreparation.ValuationDependencies, ct, activePrices: []);
            var prepared = RiskEngine.PrepareConnected(market.Valuation, market.Bindings, [group.Portfolio], market.Authority, ct);
            var run = RiskEngine.CalculateExact(prepared, [], RiskEngine.ExactNumericalPolicy, ct, RiskDetail.Holdings);

            foreach (var posVal in run.Groups.Single().BasePositions)
            {
                var pos = posByKey[(posVal.TradeId, posVal.BindingId)];
                var arr = group.Instruments[pos.InstrumentId];
                var arrCtx = new SideValuationContext(
                    group.Snapshot,
                    new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
                var sideVal = (IsoArrSideValuation)arr.ArrSide.PV(arrCtx);
                values.Add((posVal.TradeId, posVal.BindingId), new IsoArrValuationSummary(posVal.Value, sideVal.TotalHours));
            }
        }
        return values.ToImmutable();
    }

    private static async Task<IsoTransmissionRightInstrument> HydrateOptionInstrument(
        NpgsqlConnection connection,
        PreviewDatabase database,
        IsoTopologyStore topologyStore,
        IsoFtrOptionPosition position,
        MarketSnapshot snapshot,
        Dictionary<(Guid, Guid, string, DateOnly, DateOnly), (IsoMarketContract Contract, PowerClock Clock, DateOnly[] Holidays)> marketCache,
        CancellationToken ct)
    {
        var inst = position.Instrument;
        var refCat = inst.Id("iso_reference_catalog_id");
        var refRev = inst.Id("iso_reference_revision_id");
        var isoCode = inst.Text("iso_market_code");
        var from = DateOnly.ParseExact(inst.Text("delivery_from"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = DateOnly.ParseExact(inst.Text("delivery_to"), "yyyy-MM-dd", CultureInfo.InvariantCulture);

        var mKey = (refCat, refRev, isoCode, from, to);
        if (!marketCache.TryGetValue(mKey, out var marketTuple))
        {
            marketTuple = await topologyStore.LoadContractAndCalendar(connection, refCat, refRev, isoCode, from, to, ct);
            marketCache[mKey] = marketTuple;
        }
        var (contract, clock, holidays) = marketTuple;
        var defRev = new DefinitionRevision(database.Manifest.CatalogId, position.Definition);
        var valPolicy = IsoFtrWire.ParseOptionValuationPolicy(inst.Text("valuation_policy"));
        var settlePolicy = IsoFtrWire.ParseOptionSettlementPolicy(inst.Text("option_settlement_policy"));
        IsoFtrVolatilityInputMode? volMode = inst.OptionalText("volatility_input_mode") is { } vm
            ? IsoFtrWire.ParseVolatilityInputMode(vm)
            : null;
        var energyUnit = new PriceUnit(contract.Currency, contract.EnergyQuantity, ExactDecimal.Parse("1"));
        var mwUnit = new PriceUnit(contract.Currency, contract.PowerQuantity, ExactDecimal.Parse("1"));
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;

        IsoPathCongestionOptionSide? optSide = null;
        IsoFtrAcquisitionSide? acqSide = null;

        foreach (var member in position.Members.EnumerateArray())
        {
            var sideId = member.Id("side_id");
            var role = member.Text("role");
            var terms = member.GetProperty("terms");

            if (role == "path_congestion_option")
            {
                var srcId = terms.Id("sourceNodeId");
                var sinkId = terms.Id("sinkNodeId");
                var sinkSp = terms.OptionalText("sinkSettlementPointType");
                var touCode = terms.Text("touClassCode");
                var touGrid = IsoFtrPortfolio.ParseTouGrid(terms.GetProperty("touGrid"));
                var actualRule = IsoFtrPortfolio.ParseActualRule(terms.GetProperty("actualRule"));
                var periods = ParseOptionPeriods(terms.GetProperty("periods"), defRev);

                var srcActuals = await IsoFtrPortfolio.LoadNodeDaActuals(
                    connection, database.Manifest.CatalogId, contract, srcId, from, to, clock, energyUnit, knownAt, ct);
                var sinkActuals = await IsoFtrPortfolio.LoadNodeDaActuals(
                    connection, database.Manifest.CatalogId, contract, sinkId, from, to, clock, energyUnit, knownAt, ct);

                var includeMta = valPolicy == IsoFtrOptionValuationPolicy.MarkToAuctionOption;
                var includeDets = settlePolicy == IsoFtrOptionSettlementPolicy.ErcotRnPtpOptionDerated;
                ImmutableArray<IsoFtrOptionPeriodMtaMark> mtaMarks = [];
                ImmutableArray<IsoOptionHourBillingDeterminant> dets = [];
                if (includeMta || includeDets)
                {
                    (mtaMarks, dets) = await LoadOptionEvidence(
                        connection, database.Manifest.CatalogId, contract, srcId, sinkId, touCode,
                        from, to, periods, clock, touGrid, holidays, energyUnit, knownAt, includeMta, includeDets, ct);
                }
                var binding = srcActuals.IsEmpty && sinkActuals.IsEmpty && mtaMarks.IsEmpty && dets.IsEmpty
                    ? null
                    : new IsoFtrOptionMarketBinding(srcActuals, sinkActuals, mtaMarks, dets);

                optSide = new IsoPathCongestionOptionSide(
                    sideId, contract, srcId, sinkId, sinkSp, touCode, touGrid, clock,
                    valPolicy, settlePolicy, volMode, actualRule, periods, NeutralCalendars, binding);
            }
            else if (role == "acquisition_cost")
            {
                var billPol = IsoFtrWire.ParseBillingSchedulePolicy(terms.Text("billingSchedulePolicy"));
                var unitBasis = IsoAuctionMarkNormalizer.ParsePriceUnitBasis(terms.Text("priceUnitBasis"));
                var totalPerMw = ExactDecimal.Parse(terms.Text("totalPerMwPrice"));
                var acqFrom = terms.OptionalText("deliveryFrom") is { } af ? DateOnly.ParseExact(af, "yyyy-MM-dd", CultureInfo.InvariantCulture) : from;
                var acqTo = terms.OptionalText("deliveryTo") is { } at ? DateOnly.ParseExact(at, "yyyy-MM-dd", CultureInfo.InvariantCulture) : to;
                var installments = terms.GetProperty("installments").EnumerateArray().Select(el =>
                    new IsoFtrAcquisitionInstallment(
                        DateOnly.ParseExact(el.Text("deliveryFrom"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        DateOnly.ParseExact(el.Text("deliveryTo"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        DateTimeOffset.Parse(el.Text("paymentAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                        new ExactRatio(
                            BigInteger.Parse(el.Text("allocationNumerator"), CultureInfo.InvariantCulture),
                            BigInteger.Parse(el.Text("allocationDenominator"), CultureInfo.InvariantCulture)))).ToImmutableArray();
                acqSide = new IsoFtrAcquisitionSide(
                    sideId, contract, billPol, unitBasis, new UnitPrice(totalPerMw, mwUnit), installments, NeutralCalendars, acqFrom, acqTo);
            }
        }

        if (optSide is null || acqSide is null)
            throw Invalid("ISO FTR option instrument is missing its option congestion or acquisition cost Side.");
        return IsoTransmissionRightInstrument.CreateOption(position.InstrumentId, optSide, acqSide);
    }

    private static async Task<IsoArrInstrument> HydrateArrInstrument(
        NpgsqlConnection connection,
        PreviewDatabase database,
        IsoTopologyStore topologyStore,
        IsoArrPosition position,
        MarketSnapshot snapshot,
        Dictionary<(Guid, Guid, string, DateOnly, DateOnly), (IsoMarketContract Contract, PowerClock Clock, DateOnly[] Holidays)> marketCache,
        CancellationToken ct)
    {
        var inst = position.Instrument;
        var refCat = inst.Id("iso_reference_catalog_id");
        var refRev = inst.Id("iso_reference_revision_id");
        var isoCode = inst.Text("iso_market_code");
        var from = DateOnly.ParseExact(inst.Text("delivery_from"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = DateOnly.ParseExact(inst.Text("delivery_to"), "yyyy-MM-dd", CultureInfo.InvariantCulture);

        var mKey = (refCat, refRev, isoCode, from, to);
        if (!marketCache.TryGetValue(mKey, out var marketTuple))
        {
            marketTuple = await topologyStore.LoadContractAndCalendar(connection, refCat, refRev, isoCode, from, to, ct);
            marketCache[mKey] = marketTuple;
        }
        var (contract, clock, holidays) = marketTuple;
        var energyUnit = new PriceUnit(contract.Currency, contract.EnergyQuantity, ExactDecimal.Parse("1"));
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;

        var sideTerms = inst.GetProperty("side_terms");
        var srcId = inst.Id("source_node_id");
        var sinkId = inst.Id("sink_node_id");
        var touCode = inst.Text("tou_class_code");
        var touGrid = IsoFtrPortfolio.ParseTouGrid(sideTerms.GetProperty("touGrid"));
        var periods = sideTerms.GetProperty("periods").EnumerateArray().Select(p => new IsoArrPeriodTerm(
            DateOnly.ParseExact(p.Text("deliveryFrom"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(p.Text("deliveryTo"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(p.Text("paymentAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)))
            .ToImmutableArray();

        var clearing = await LoadArrClearingBinding(
            connection, database.Manifest.CatalogId, contract, position.LinkedAuctionId,
            srcId, sinkId, touCode, clock, touGrid.ToTimeOfUse(), holidays, energyUnit, knownAt, ct);

        var side = new IsoArrSide(
            inst.Id("side_id"), contract, srcId, sinkId, touCode, touGrid, clock,
            position.StageCode, position.LinkedAuctionId, periods, NeutralCalendars, clearing);
        return new IsoArrInstrument(position.InstrumentId, side);
    }

    private static async Task<(ImmutableArray<IsoFtrOptionPeriodMtaMark> MtaMarks, ImmutableArray<IsoOptionHourBillingDeterminant> Determinants)> LoadOptionEvidence(
        NpgsqlConnection connection,
        Guid catalogId,
        IsoMarketContract contract,
        Guid sourceNodeId,
        Guid sinkNodeId,
        string touClassCode,
        DateOnly from,
        DateOnly to,
        ImmutableArray<IsoOptionPeriodTerm> periods,
        PowerClock clock,
        IsoFtrTouGridTerm touGrid,
        DateOnly[] holidays,
        PriceUnit energyUnit,
        DateTimeOffset knownAt,
        bool includeMta,
        bool includeDeterminants,
        CancellationToken ct)
    {
        var fromUtc = clock.StartOfDay(from).ToUniversalTime();
        var toUtc = clock.StartOfDay(to).ToUniversalTime();
        await using var cmd = new NpgsqlCommand(
            "SELECT security.read_iso_ftr_option_evidence($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)::text", connection);
        cmd.Parameters.AddWithValue(catalogId);
        cmd.Parameters.AddWithValue(contract.Reference.CatalogId);
        cmd.Parameters.AddWithValue(contract.Reference.RevisionId);
        cmd.Parameters.AddWithValue(contract.Code);
        cmd.Parameters.AddWithValue(sourceNodeId);
        cmd.Parameters.AddWithValue(sinkNodeId);
        cmd.Parameters.AddWithValue(touClassCode);
        cmd.Parameters.AddWithValue(fromUtc);
        cmd.Parameters.AddWithValue(toUtc);
        cmd.Parameters.AddWithValue(includeMta);
        cmd.Parameters.AddWithValue(includeDeterminants);
        var json = (string)(await cmd.ExecuteScalarAsync(ct))!;
        using var doc = JsonDocument.Parse(json);

        var mtaBuilder = ImmutableArray.CreateBuilder<IsoFtrOptionPeriodMtaMark>();
        if (includeMta)
        {
            var mask = touGrid.ToTimeOfUse();
            var rows = doc.RootElement.GetProperty("mtaMarks").EnumerateArray().ToArray();
            foreach (var period in periods)
            {
                var candidates = new List<(JsonElement Row, DateOnly From, DateOnly To, DateTimeOffset ClearingAt, int Round)>();
                foreach (var r in rows)
                {
                    var dFrom = DateOnly.ParseExact(r.Text("deliveryFrom"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var dTo = DateOnly.ParseExact(r.Text("deliveryTo"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (dFrom != period.DeliveryFrom || dTo != period.DeliveryTo) continue;
                    var clearingAt = DateTimeOffset.Parse(r.Text("clearingKnownAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
                    if (clearingAt > knownAt) continue;
                    candidates.Add((r, dFrom, dTo, clearingAt, r.GetProperty("roundNumber").GetInt32()));
                }
                if (candidates.Count == 0) continue;
                var best = candidates[0];
                if (candidates.Count > 1 && candidates[1].ClearingAt == best.ClearingAt && candidates[1].Round == best.Round)
                    throw new MarketDataException("iso_ftr_mta_ambiguous",
                        $"Multiple cleared option MTA auctions tie on clearing time and round for period {period.DeliveryFrom:yyyy-MM-dd} to {period.DeliveryTo:yyyy-MM-dd}.");

                var chosen = best.Row;
                var auction = new IsoAuctionDefinition(
                    chosen.Id("auctionId"), chosen.Text("isoMarketCode"),
                    IsoAuctionMarkNormalizer.ParseAuctionKind(chosen.Text("auctionKind")),
                    chosen.Text("auctionCode"), best.Round, best.From, best.To, best.ClearingAt, chosen.Text("status"));
                var clearing = new IsoAuctionClearingPrice(
                    chosen.Id("markId"), auction.Id, chosen.Text("touClassCode"), IsoRightType.Option,
                    null, sourceNodeId, sinkNodeId,
                    ExactDecimal.Parse(chosen.Text("clearingPrice")),
                    IsoAuctionMarkNormalizer.ParsePriceUnitBasis(chosen.Text("priceUnitBasis")),
                    new ReferenceKey(contract.Reference, chosen.Text("currencyCode")),
                    chosen.Text("provenanceKind"), chosen.Text("documentSha256"));
                var mta = IsoFtrOptionMtaMark.Create(contract, clearing, auction, clock, mask, holidays, energyUnit);
                mtaBuilder.Add(new IsoFtrOptionPeriodMtaMark(period.DeliveryFrom, period.DeliveryTo, mta));
            }
        }

        var detBuilder = ImmutableArray.CreateBuilder<IsoOptionHourBillingDeterminant>();
        if (includeDeterminants)
        {
            foreach (var d in doc.RootElement.GetProperty("determinants").EnumerateArray())
            {
                if (!string.Equals(d.Text("currencyCode"), contract.Currency.Code, StringComparison.OrdinalIgnoreCase))
                    throw new MarketDataException("ercot_rn_option_determinants",
                        $"ERCOT §7.9.1.2 billing determinant currency '{d.Text("currencyCode")}' does not match ISO market currency '{contract.Currency.Code}'.");
                var hStart = DateTimeOffset.Parse(d.Text("hourStartUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
                var detKnown = d.OptionalText("knownFrom") is { } kf
                    ? DateTimeOffset.Parse(kf, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
                    : knownAt;
                if (detKnown > knownAt) continue;
                detBuilder.Add(new IsoOptionHourBillingDeterminant(
                    d.Id("id"),
                    hStart,
                    ExactMoney.Parse(d.Text("deratingAmountPerMw"), contract.Currency),
                    ExactMoney.Parse(d.Text("hedgeValuePerMw"), contract.Currency),
                    detKnown));
            }
        }

        return (mtaBuilder.ToImmutable(), detBuilder.ToImmutable());
    }

    private static async Task<IsoArrClearingBinding?> LoadArrClearingBinding(
        NpgsqlConnection connection,
        Guid catalogId,
        IsoMarketContract contract,
        Guid linkedAuctionId,
        Guid sourceNodeId,
        Guid sinkNodeId,
        string touClassCode,
        PowerClock clock,
        TimeOfUse mask,
        DateOnly[] holidays,
        PriceUnit energyUnit,
        DateTimeOffset knownAt,
        CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT security.read_iso_arr_clearing_evidence($1,$2,$3,$4,$5,$6,$7,$8)::text", connection);
        cmd.Parameters.AddWithValue(catalogId);
        cmd.Parameters.AddWithValue(contract.Reference.CatalogId);
        cmd.Parameters.AddWithValue(contract.Reference.RevisionId);
        cmd.Parameters.AddWithValue(contract.Code);
        cmd.Parameters.AddWithValue(linkedAuctionId);
        cmd.Parameters.AddWithValue(sourceNodeId);
        cmd.Parameters.AddWithValue(sinkNodeId);
        cmd.Parameters.AddWithValue(touClassCode);
        var json = (string)(await cmd.ExecuteScalarAsync(ct))!;
        using var doc = JsonDocument.Parse(json);

        var auctEl = doc.RootElement.GetProperty("auction");
        if (auctEl.ValueKind != JsonValueKind.Object) return null;
        var status = auctEl.Text("status");
        if (status is not ("cleared" or "finalized") || auctEl.OptionalText("clearingKnownAt") is not { } ck)
            return null;
        var clearAt = DateTimeOffset.Parse(ck, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        if (clearAt > knownAt) return null;

        var auction = new IsoAuctionDefinition(
            auctEl.Id("auctionId"), auctEl.Text("isoMarketCode"),
            IsoAuctionMarkNormalizer.ParseAuctionKind(auctEl.Text("auctionKind")),
            auctEl.Text("auctionCode"), auctEl.GetProperty("roundNumber").GetInt32(),
            DateOnly.ParseExact(auctEl.Text("deliveryFrom"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(auctEl.Text("deliveryTo"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            clearAt, status);

        IsoAuctionClearingPrice? pathMark = null;
        IsoAuctionClearingPrice? srcMark = null;
        IsoAuctionClearingPrice? sinkMark = null;

        foreach (var m in doc.RootElement.GetProperty("marks").EnumerateArray())
        {
            Guid? nodeId = m.OptionalText("nodeId") is { } n ? Guid.Parse(n) : null;
            Guid? sId = m.OptionalText("sourceNodeId") is { } s ? Guid.Parse(s) : null;
            Guid? kId = m.OptionalText("sinkNodeId") is { } k ? Guid.Parse(k) : null;
            var price = new IsoAuctionClearingPrice(
                m.Id("markId"), auction.Id, m.Text("touClassCode"), IsoRightType.Obligation,
                nodeId, sId, kId,
                ExactDecimal.Parse(m.Text("clearingPrice")),
                IsoAuctionMarkNormalizer.ParsePriceUnitBasis(m.Text("priceUnitBasis")),
                new ReferenceKey(contract.Reference, m.Text("currencyCode")),
                m.Text("provenanceKind"), m.Text("documentSha256"));
            if (sId == sourceNodeId && kId == sinkNodeId) pathMark = price;
            else if (nodeId == sourceNodeId) srcMark = price;
            else if (nodeId == sinkNodeId) sinkMark = price;
        }

        if (srcMark is not null && sinkMark is not null && pathMark is not null)
            throw new MarketDataException("iso_arr_clearing_ambiguous",
                "Both nodal and path clearing marks exist for this ARR linked auction; resolve the ambiguity explicitly.");

        if (srcMark is not null && sinkMark is not null)
            return IsoArrClearingBinding.FromNodalAuctionMarks(contract, auction, srcMark, sinkMark, clock, mask, holidays, energyUnit, clearAt);

        if (pathMark is not null)
        {
            var norm = IsoAuctionMarkNormalizer.NormalizeToHourlyRate(contract, pathMark, auction, clock, mask, holidays, energyUnit);
            return IsoArrClearingBinding.FromNormalizedHourlyRate(auction.Id, pathMark.Id, pathMark.Id, norm, clearAt);
        }

        return null;
    }

    private static ImmutableArray<IsoOptionPeriodTerm> ParseOptionPeriods(JsonElement arr, DefinitionRevision defRev) =>
        [..arr.EnumerateArray().Select(p =>
        {
            CurveRequest? pathCurve = p.OptionalText("pathCurveCode") is { } pc && p.OptionalText("pathContractId") is { } pci
                ? new CurveRequest(new CurveKey(defRev, pc), new ContractKey(defRev, Guid.Parse(pci))) : null;
            CurveRequest? sinkCurve = p.OptionalText("sinkCurveCode") is { } kc && p.OptionalText("sinkContractId") is { } kci
                ? new CurveRequest(new CurveKey(defRev, kc), new ContractKey(defRev, Guid.Parse(kci))) : null;
            CurveRequest? srcCurve = p.OptionalText("sourceCurveCode") is { } sc && p.OptionalText("sourceContractId") is { } sci
                ? new CurveRequest(new CurveKey(defRev, sc), new ContractKey(defRev, Guid.Parse(sci))) : null;
            ExactDecimal? pathVol = p.OptionalText("pathSpreadNormalVol") is { } pv ? ExactDecimal.Parse(pv) : null;
            ExactDecimal? sinkVol = p.OptionalText("sinkNormalVol") is { } kv ? ExactDecimal.Parse(kv) : null;
            ExactDecimal? srcVol = p.OptionalText("sourceNormalVol") is { } sv ? ExactDecimal.Parse(sv) : null;
            ExactDecimal? corr = p.OptionalText("nodalCorrelation") is { } co ? ExactDecimal.Parse(co) : null;

            return new IsoOptionPeriodTerm(
                DateOnly.ParseExact(p.Text("deliveryFrom"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateOnly.ParseExact(p.Text("deliveryTo"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(p.Text("paymentAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                pathCurve, sinkCurve, srcCurve, pathVol, sinkVol, srcVol, corr);
        })];

    private static MarketDataException Invalid(string message) => new("iso_ftr_market_context", message);
}
