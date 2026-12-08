using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.MarketData.Iso.Ftr;

internal sealed record IsoCongestionPeriodPlan(
    int Ordinal,
    IsoFtrPeriodTerm Term,
    ImmutableArray<PowerInterval> Hours,
    ImmutableArray<DeliveryInterval> DeliveryIntervals,
    ScheduleRow Row);

public sealed record IsoCongestionSideSchedule : SideSchedule
{
    internal ImmutableArray<IsoCongestionPeriodPlan> Plans { get; }
    private readonly Func<SideValuationContext, SideValuation> evaluator;
    private readonly Func<MarketSnapshot, ImmutableArray<CurveRequest>> dependenciesAt;
    private readonly ImmutableArray<CurveRequest> dependencies;

    public override ImmutableArray<CurveRequest> Dependencies => dependencies;
    public override IReadOnlyList<ScheduleRow> Rows { get; }
    public int TotalEligibleHours => Plans.Sum(p => p.Hours.Length);

    internal IsoCongestionSideSchedule(
        Guid sideId,
        ReferenceKey currency,
        Quantity unitQuantity,
        string implementation,
        ImmutableArray<IsoCongestionPeriodPlan> plans,
        ImmutableArray<CurveRequest> dependencies,
        Func<MarketSnapshot, ImmutableArray<CurveRequest>> dependenciesAt,
        Func<SideValuationContext, SideValuation> evaluator)
        : base(sideId, currency, unitQuantity, implementation)
    {
        Plans = plans;
        this.dependencies = dependencies;
        this.dependenciesAt = dependenciesAt;
        this.evaluator = evaluator;
        Rows = [..plans.Select(p => p.Row)];
    }

    public override ImmutableArray<CurveRequest> DependenciesAt(MarketSnapshot snapshot) => dependenciesAt(snapshot);
    public override SideValuation Evaluate(SideValuationContext context) => evaluator(context);
}

public sealed record IsoCongestionSideValuation : SideValuation
{
    public ImmutableArray<ScheduleRowValue> Rows { get; }
    public int SettledHours { get; }
    public int UnsettledHours { get; }
    public int TotalHours => SettledHours + UnsettledHours;

    internal IsoCongestionSideValuation(
        IsoCongestionSideSchedule schedule,
        SideValuationContext context,
        ImmutableArray<ScheduleRowValue> rows,
        int settledHours,
        int unsettledHours)
        : base(schedule, context, rows.Select(r => r.RequirePresentValue()).Aggregate((a, b) => a.Add(b)))
    {
        Rows = rows;
        SettledHours = settledHours;
        UnsettledHours = unsettledHours;
    }

    public override SideScheduleSnapshot InspectSchedule(string manifest, ExactDecimal scale, SignedRatio coefficient, Func<DateOnly, DateTimeOffset> boundary) =>
        SideScheduleSnapshot.FromRows(this, Rows, manifest, scale, coefficient, boundary);
}

[EconomicDefinition("iso_node_congestion_side_v1")]
public sealed record IsoNodeCongestionSide : Side
{
    public const string Implementation = "iso_node_congestion_side_v1";
    private static readonly ExactDecimal One = ExactDecimal.Parse("1");
    private static readonly ExactDecimal MinusOne = ExactDecimal.Parse("-1");
    private static readonly ConditionalWeakTable<IsoNodeCongestionSide, IsoCongestionSideSchedule> ScheduleCache = new();

    [IdentityField] public ReferenceKey IsoMarketKey { get; }
    [IdentityField] public string IsoMarketCode { get; }
    [IdentityField] public Guid NodeId { get; }
    [IdentityField] public IsoFtrSettlementMeasure SettlementMeasure { get; }
    [IdentityField] public int CongestionPayoffSign { get; }
    [IdentityField] public string TouClassCode { get; }
    [IdentityField] public IsoFtrTouGridTerm TouGrid { get; }
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public int IntervalMinutes => TouGrid.IntervalMinutes;
    [IdentityField] public ReferenceKey Currency { get; }
    [IdentityField] public ReferenceKey PowerQuantity { get; }
    [IdentityField] public ReferenceKey EnergyQuantity { get; }
    [IdentityField] public IsoFtrValuationPolicy ValuationPolicy { get; }
    [IdentityField] public IsoFtrActualRuleTerm ActualRule { get; }
    [IdentityField] public ImmutableArray<IsoFtrPeriodTerm> Periods { get; }

    public Quantity UnitQuantity { get; }
    public PriceUnit EnergyPriceUnit { get; }
    public PowerClock Clock { get; }
    public IsoFtrNodeMarketBinding? MarketBinding { get; }

    public override DefinitionIdentity? PricingBindingIdentity => MarketBinding is null ? null : DefinitionIdentity.For(MarketBinding);

    public override ImmutableArray<CurveRequest> Dependencies =>
        ValuationPolicy == IsoFtrValuationPolicy.MarkToAuctionNodal
            ? []
            : [..Periods.Select(p => p.ForwardCurve!.Value).Distinct()];

    public IsoNodeCongestionSide(
        Guid id,
        IsoMarketContract market,
        Guid nodeId,
        string touClassCode,
        IsoFtrTouGridTerm touGrid,
        PowerClock clock,
        IsoFtrValuationPolicy valuationPolicy,
        IsoFtrActualRuleTerm actualRule,
        ImmutableArray<IsoFtrPeriodTerm> periods,
        SideCalendarPolicy calendarPolicy,
        IsoFtrNodeMarketBinding? marketBinding = null)
        : base(id, calendarPolicy)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(touGrid);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(actualRule);

        if (nodeId == Guid.Empty)
            throw new MarketDataException("iso_ftr_side", "Supply an exact pricing node identity.");
        if (string.IsNullOrWhiteSpace(touClassCode) || touClassCode.Length > 64)
            throw new MarketDataException("iso_ftr_side", "Supply an explicit ISO TOU class code.");
        if (valuationPolicy is not (IsoFtrValuationPolicy.NodalCongestionCurve or IsoFtrValuationPolicy.MarkToAuctionNodal))
            throw new MarketDataException("iso_ftr_valuation_policy",
                "Nodal congestion sides support only nodal_congestion_curve_v1 or mark_to_auction_nodal_v1.");
        if (market.DaSettlementMinutes != 60)
            throw new MarketDataException("iso_ftr_side", "ISO FTR nodal congestion sides require a 60-minute day-ahead contract.");
        if (clock.Fingerprint != touGrid.ClockFingerprint)
            throw new MarketDataException("iso_ftr_clock", "Market clock must match the pinned TOU grid fingerprint.");
        _ = actualRule.ToIntervalActualRule(clock);

        ValidatePeriods(periods, requireForwardCurve: valuationPolicy == IsoFtrValuationPolicy.NodalCongestionCurve);

        IsoMarketKey = new ReferenceKey(market.Reference, market.Code);
        IsoMarketCode = market.Code;
        NodeId = nodeId;
        SettlementMeasure = market.FtrSettlementMeasure;
        CongestionPayoffSign = market.CongestionPayoffSign;
        TouClassCode = touClassCode;
        TouGrid = touGrid;
        DeliveryFrom = periods[0].DeliveryFrom;
        DeliveryTo = periods[^1].DeliveryTo;
        Currency = market.Currency;
        PowerQuantity = market.PowerQuantity;
        EnergyQuantity = market.EnergyQuantity;
        ValuationPolicy = valuationPolicy;
        ActualRule = actualRule;
        Periods = periods;
        UnitQuantity = new Quantity(One, PowerQuantity);
        EnergyPriceUnit = new PriceUnit(Currency, EnergyQuantity, One);
        Clock = clock;
        MarketBinding = marketBinding;

        if (marketBinding is not null)
        {
            foreach (var mta in marketBinding.MtaMarks)
            {
                if (mta.Mark.NodeId != nodeId || mta.Mark.NormalizedHourlyRate.Unit != EnergyPriceUnit)
                    throw new MarketDataException("iso_ftr_mta_mark",
                        "Nodal MTA mark must match the Side's exact pricing node and market energy price unit.");
            }
            foreach (var actual in marketBinding.Actuals)
            {
                if (actual.Price.Unit != EnergyPriceUnit)
                    throw new MarketDataException("iso_ftr_actual",
                        "Captured DA actual prices must match the ISO market's exact currency and energy price unit.");
            }
        }
    }

    public override ImmutableArray<CurveRequest> DependenciesAt(MarketSnapshot snapshot)
    {
        if (snapshot is null || !TradingInstant.IsSupported(snapshot.ValuationAt))
            throw new MarketDataException("side_context", "An explicit supported valuation snapshot is required.");
        if (ValuationPolicy == IsoFtrValuationPolicy.MarkToAuctionNodal)
            return [];

        var schedule = (IsoCongestionSideSchedule)GenerateSchedule();
        var rule = ActualRule.ToIntervalActualRule(Clock);
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;
        var actualStarts = IndexActuals(MarketBinding?.Actuals ?? [], knownAt);

        var active = ImmutableArray.CreateBuilder<CurveRequest>();
        var seen = new HashSet<CurveRequest>();
        foreach (var plan in schedule.Plans)
        {
            var curve = plan.Term.ForwardCurve!.Value;
            if (seen.Contains(curve)) continue;
            var hasLiveHour = false;
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (snapshot.ValuationAt >= interval.End) continue;
                if (actualStarts.TryGetValue(interval.Start, out var act) &&
                    IsEligibleActual(rule, act, interval, snapshot.ValuationAt))
                    continue;
                hasLiveHour = true;
                break;
            }
            if (hasLiveHour)
            {
                seen.Add(curve);
                active.Add(curve);
            }
        }
        return active.ToImmutable();
    }

    public override SideSchedule GenerateSchedule() => ScheduleCache.GetValue(this, static side => side.BuildSchedule());

    private IsoCongestionSideSchedule BuildSchedule()
    {
        var plans = ImmutableArray.CreateBuilder<IsoCongestionPeriodPlan>(Periods.Length);
        for (var i = 0; i < Periods.Length; i++)
        {
            var term = Periods[i];
            var hours = TouGrid.CompileHours(term.DeliveryFrom, term.DeliveryTo, Clock);
            if (hours.IsEmpty)
                throw new MarketDataException("iso_ftr_period",
                    $"Settlement period {term.DeliveryFrom:yyyy-MM-dd} to {term.DeliveryTo:yyyy-MM-dd} contains zero eligible TOU hours.");
            var deliveries = hours.Select(h => h.Delivery).ToImmutableArray();
            var valueTerm = new ValueSideTerm(
                i, ComponentKind.Payment, hours[0].Start, hours[^1].End, term.PaymentAt,
                new SidePaymentKey(Id, i, term.PaymentAt, Currency), term.ForwardCurve);
            var row = new ScheduleRow(new ValueScheduleRow(Id, Currency, UnitQuantity, valueTerm, Implementation));
            plans.Add(new IsoCongestionPeriodPlan(i, term, hours, deliveries, row));
        }
        return new IsoCongestionSideSchedule(
            Id, Currency, UnitQuantity, Implementation, plans.ToImmutable(),
            Dependencies, DependenciesAt, Evaluate);
    }

    public override SideValuation PV(SideValuationContext context) => Evaluate(context);

    private IsoCongestionSideValuation Evaluate(SideValuationContext context)
    {
        if (context is null)
            throw new MarketDataException("side_context", "Supply an explicit side valuation context.");

        var schedule = (IsoCongestionSideSchedule)GenerateSchedule();
        var snapshot = context.Snapshot;
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;
        var rule = ActualRule.ToIntervalActualRule(Clock);
        var allActuals = MarketBinding?.Actuals ?? [];
        if (allActuals.Any(a => a.KnownAt > knownAt))
            throw new MarketDataException("iso_ftr_actual", "Captured DA actual prices must be known at or before the active knowledge cutoff.");

        var actualByStart = IndexActuals(allActuals, maxKnownAt: null);

        var mtaByPeriod = new Dictionary<(DateOnly, DateOnly), IsoFtrNodalMtaMark>();
        foreach (var mta in MarketBinding?.MtaMarks ?? [])
        {
            if (!mtaByPeriod.TryAdd((mta.DeliveryFrom, mta.DeliveryTo), mta.Mark))
                throw new MarketDataException("iso_ftr_mta_mark", "Duplicate nodal MTA clearing mark for the same settlement period.");
        }

        var periodResults = new (IsoCongestionPeriodPlan Plan, ExactMoney Amount, ExactUnitPrice MeanRate, bool HasProjected, int Settled, int Unsettled)[schedule.Plans.Length];
        var undueKeys = ImmutableArray.CreateBuilder<SidePaymentKey>();
        var totalSettled = 0;
        var totalUnsettled = 0;
        var oneMwh = new Quantity(One, EnergyQuantity);

        for (var i = 0; i < schedule.Plans.Length; i++)
        {
            var plan = schedule.Plans[i];
            var periodActuals = new List<IntervalActual>();
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (actualByStart.TryGetValue(interval.Start, out var act))
                    periodActuals.Add(act);
            }

            var hasLiveNeeded = false;
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (snapshot.ValuationAt >= interval.End) continue;
                if (actualByStart.TryGetValue(interval.Start, out var act) && IsEligibleActual(rule, act, interval, snapshot.ValuationAt))
                    continue;
                hasLiveNeeded = true;
                break;
            }

            ExactUnitPrice? liveRate = null;
            ImmutableHashSet<ObservationKey> liveLineage = [];
            if (hasLiveNeeded)
            {
                if (ValuationPolicy == IsoFtrValuationPolicy.NodalCongestionCurve)
                {
                    var curvePrice = context.ExactPrice(plan.Term.ForwardCurve!.Value);
                    if (curvePrice.Unit != EnergyPriceUnit)
                        throw new MarketDataException("iso_ftr_unit_mismatch",
                            "Nodal congestion forward curve price unit must match the ISO market currency and energy unit with multiplier 1.");
                    liveRate = curvePrice;
                }
                else
                {
                    if (!mtaByPeriod.TryGetValue((plan.Term.DeliveryFrom, plan.Term.DeliveryTo), out var mtaMark))
                        throw new MarketDataException("iso_ftr_mta_missing",
                            $"Certified nodal MTA clearing mark is missing for period {plan.Term.DeliveryFrom:yyyy-MM-dd} to {plan.Term.DeliveryTo:yyyy-MM-dd}.");
                    liveRate = mtaMark.NormalizedHourlyRate;
                }
            }

            var forwards = new Dictionary<DateTimeOffset, IntervalPrice>(hasLiveNeeded ? plan.DeliveryIntervals.Length : 0);
            if (liveRate is not null)
            {
                foreach (var interval in plan.DeliveryIntervals)
                    forwards[interval.Start] = new IntervalPrice(interval, liveRate, liveLineage);
            }

            var resolutions = IntervalPricing.Resolve(
                plan.DeliveryIntervals, EnergyPriceUnit, forwards, periodActuals, rule, snapshot.ValuationAt, knownAt);

            var periodCash = ExactMoney.Zero(Currency);
            var settled = 0;
            var unsettled = 0;
            foreach (var res in resolutions)
            {
                if (res.State == IntervalPriceState.Unresolved || res.Price is null)
                    throw new MarketDataException("iso_ftr_unresolved_interval",
                        $"Ended delivery hour starting {res.Start:O} has no captured DA actual yet.");
                if (res.State == IntervalPriceState.Actual) settled++;
                else unsettled++;

                var signedRate = CongestionPayoffSign == 1 ? res.Price : res.Price.Scale(MinusOne);
                periodCash = periodCash.Add(signedRate.ExactTimes(oneMwh));
            }

            if (PaymentDatePolicy.IsOverdue(plan.Term.PaymentAt, snapshot.ValuationAt) && unsettled > 0)
                throw new MarketDataException("side_payment_due", "Overdue FTR settlement period still has unsettled delivery hours.");

            if (!PaymentDatePolicy.IsDue(plan.Term.PaymentAt, snapshot.ValuationAt))
                undueKeys.Add(plan.Row.Key);

            var meanRate = ExactUnitPrice.FromFraction(periodCash.Ratio.Numerator, periodCash.Ratio.Denominator * plan.DeliveryIntervals.Length, EnergyPriceUnit);
            periodResults[i] = (plan, periodCash, meanRate, unsettled > 0, settled, unsettled);
            totalSettled += settled;
            totalUnsettled += unsettled;
        }

        var factors = undueKeys.Count == 0
            ? ImmutableDictionary<SidePaymentKey, SidePaymentFactor>.Empty
            : SidePaymentSchedule.ResolveFactors(context.Discounting, snapshot, undueKeys.ToImmutable());

        var rows = ImmutableArray.CreateBuilder<ScheduleRowValue>(periodResults.Length);
        foreach (var item in periodResults)
        {
            var factor = factors.GetValueOrDefault(item.Plan.Row.Key);
            var pv = factor is null ? item.Amount : item.Amount.Scale(factor.DiscountFactor);
            rows.Add(new ScheduleRowValue(
                Id, null, ComponentKind.Payment, null, ExactQuantity.FromQuantity(UnitQuantity),
                VolumeState.Contractual, null, [], [],
                [new(ExactQuantity.FromQuantity(UnitQuantity), item.MeanRate,
                    item.HasProjected ? RowPriceState.Projected : RowPriceState.Actual,
                    item.Plan.Term.ForwardCurve?.Curve, null, One, null)],
                item.Amount, One, Implementation, item.Plan.Term.PaymentAt, factor, pv, null, null,
                ValueCoverage.UnpaidCashPresentValue, null)
            { Row = item.Plan.Row });
        }

        return new IsoCongestionSideValuation(schedule, context, rows.ToImmutable(), totalSettled, totalUnsettled);
    }

    internal static void ValidatePeriods(ImmutableArray<IsoFtrPeriodTerm> periods, bool requireForwardCurve)
    {
        if (periods.IsDefaultOrEmpty || periods.Length > 120 || periods.Any(p => p is null))
            throw new MarketDataException("iso_ftr_period", "Supply 1 to 120 explicit ordered contiguous FTR settlement periods.");
        for (var i = 0; i < periods.Length; i++)
        {
            var p = periods[i];
            if (i > 0 && periods[i - 1].DeliveryTo != p.DeliveryFrom)
                throw new MarketDataException("iso_ftr_period", "FTR settlement periods must be contiguous without gaps or overlaps.");
            if (requireForwardCurve && p.ForwardCurve is null)
                throw new MarketDataException("iso_ftr_curve", "Forward-curve FTR valuation requires an explicit curve request for every settlement period.");
            if (!requireForwardCurve && p.ForwardCurve is not null)
                throw new MarketDataException("iso_ftr_curve", "Mark-to-auction nodal valuation does not accept forward curve requests.");
        }
    }

    internal static bool IsEligibleActual(IntervalActualRule rule, IntervalActual actual, DeliveryInterval interval, DateTimeOffset valuationAt) =>
        rule.Version == IntervalActualRule.PjmDayAheadReplay
            ? rule.ReleaseAt(interval.OperatingDate) <= valuationAt
            : valuationAt >= interval.End || actual.KnownAt <= valuationAt;

    internal static Dictionary<DateTimeOffset, IntervalActual> IndexActuals(
        ImmutableArray<IsoFtrIntervalActualBinding> actuals,
        DateTimeOffset? maxKnownAt)
    {
        var map = new Dictionary<DateTimeOffset, IntervalActual>(actuals.IsDefault ? 0 : actuals.Length);
        if (actuals.IsDefaultOrEmpty) return map;
        foreach (var act in actuals)
        {
            if (maxKnownAt is { } cutoff && act.KnownAt > cutoff) continue;
            if (!map.TryAdd(act.Start, act.ToIntervalActual()))
                throw new MarketDataException("iso_ftr_actual", "Duplicate captured DA actual interval start.");
        }
        return map;
    }
}

[EconomicDefinition("iso_path_congestion_side_v1")]
public sealed record IsoPathCongestionSide : Side
{
    public const string Implementation = "iso_path_congestion_side_v1";
    private static readonly ExactDecimal One = ExactDecimal.Parse("1");
    private static readonly ExactDecimal MinusOne = ExactDecimal.Parse("-1");
    private static readonly ConditionalWeakTable<IsoPathCongestionSide, IsoCongestionSideSchedule> ScheduleCache = new();

    [IdentityField] public ReferenceKey IsoMarketKey { get; }
    [IdentityField] public string IsoMarketCode { get; }
    [IdentityField] public Guid SourceNodeId { get; }
    [IdentityField] public Guid SinkNodeId { get; }
    [IdentityField] public IsoFtrSettlementMeasure SettlementMeasure { get; }
    [IdentityField] public int CongestionPayoffSign { get; }
    [IdentityField] public string TouClassCode { get; }
    [IdentityField] public IsoFtrTouGridTerm TouGrid { get; }
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public int IntervalMinutes => TouGrid.IntervalMinutes;
    [IdentityField] public ReferenceKey Currency { get; }
    [IdentityField] public ReferenceKey PowerQuantity { get; }
    [IdentityField] public ReferenceKey EnergyQuantity { get; }
    [IdentityField] public IsoFtrActualRuleTerm ActualRule { get; }
    [IdentityField] public ImmutableArray<IsoFtrPeriodTerm> Periods { get; }

    public Quantity UnitQuantity { get; }
    public PriceUnit EnergyPriceUnit { get; }
    public PowerClock Clock { get; }
    public IsoFtrPathMarketBinding? MarketBinding { get; }

    public override DefinitionIdentity? PricingBindingIdentity => MarketBinding is null ? null : DefinitionIdentity.For(MarketBinding);
    public override ImmutableArray<CurveRequest> Dependencies => [..Periods.Select(p => p.ForwardCurve!.Value).Distinct()];

    public IsoPathCongestionSide(
        Guid id,
        IsoMarketContract market,
        Guid sourceNodeId,
        Guid sinkNodeId,
        string touClassCode,
        IsoFtrTouGridTerm touGrid,
        PowerClock clock,
        IsoFtrActualRuleTerm actualRule,
        ImmutableArray<IsoFtrPeriodTerm> periods,
        SideCalendarPolicy calendarPolicy,
        IsoFtrPathMarketBinding? marketBinding = null)
        : base(id, calendarPolicy)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(touGrid);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(actualRule);

        if (sourceNodeId == Guid.Empty || sinkNodeId == Guid.Empty || sourceNodeId == sinkNodeId)
            throw new MarketDataException("iso_ftr_path", "Supply distinct non-empty source and sink pricing node identities.");
        if (string.IsNullOrWhiteSpace(touClassCode) || touClassCode.Length > 64)
            throw new MarketDataException("iso_ftr_side", "Supply an explicit ISO TOU class code.");
        if (market.DaSettlementMinutes != 60)
            throw new MarketDataException("iso_ftr_side", "ISO FTR path congestion sides require a 60-minute day-ahead contract.");
        if (clock.Fingerprint != touGrid.ClockFingerprint)
            throw new MarketDataException("iso_ftr_clock", "Market clock must match the pinned TOU grid fingerprint.");
        _ = actualRule.ToIntervalActualRule(clock);

        IsoNodeCongestionSide.ValidatePeriods(periods, requireForwardCurve: true);

        IsoMarketKey = new ReferenceKey(market.Reference, market.Code);
        IsoMarketCode = market.Code;
        SourceNodeId = sourceNodeId;
        SinkNodeId = sinkNodeId;
        SettlementMeasure = market.FtrSettlementMeasure;
        CongestionPayoffSign = market.CongestionPayoffSign;
        TouClassCode = touClassCode;
        TouGrid = touGrid;
        DeliveryFrom = periods[0].DeliveryFrom;
        DeliveryTo = periods[^1].DeliveryTo;
        Currency = market.Currency;
        PowerQuantity = market.PowerQuantity;
        EnergyQuantity = market.EnergyQuantity;
        ActualRule = actualRule;
        Periods = periods;
        UnitQuantity = new Quantity(One, PowerQuantity);
        EnergyPriceUnit = new PriceUnit(Currency, EnergyQuantity, One);
        Clock = clock;
        MarketBinding = marketBinding;

        if (marketBinding is not null)
        {
            if (marketBinding.SourceActuals.Any(a => a.Price.Unit != EnergyPriceUnit) ||
                marketBinding.SinkActuals.Any(a => a.Price.Unit != EnergyPriceUnit))
                throw new MarketDataException("iso_ftr_actual", "Captured DA actual prices must match the ISO market currency and energy price unit.");
        }
    }

    public override ImmutableArray<CurveRequest> DependenciesAt(MarketSnapshot snapshot)
    {
        if (snapshot is null || !TradingInstant.IsSupported(snapshot.ValuationAt))
            throw new MarketDataException("side_context", "An explicit supported valuation snapshot is required.");
        var schedule = (IsoCongestionSideSchedule)GenerateSchedule();
        var rule = ActualRule.ToIntervalActualRule(Clock);
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;
        var srcByStart = IsoNodeCongestionSide.IndexActuals(MarketBinding?.SourceActuals ?? [], knownAt);
        var sinkByStart = IsoNodeCongestionSide.IndexActuals(MarketBinding?.SinkActuals ?? [], knownAt);

        var active = ImmutableArray.CreateBuilder<CurveRequest>();
        var seen = new HashSet<CurveRequest>();
        foreach (var plan in schedule.Plans)
        {
            var curve = plan.Term.ForwardCurve!.Value;
            if (seen.Contains(curve)) continue;
            var hasLive = false;
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (snapshot.ValuationAt >= interval.End) continue;
                if (srcByStart.TryGetValue(interval.Start, out var sAct) && sinkByStart.TryGetValue(interval.Start, out var kAct) &&
                    IsoNodeCongestionSide.IsEligibleActual(rule, sAct, interval, snapshot.ValuationAt) &&
                    IsoNodeCongestionSide.IsEligibleActual(rule, kAct, interval, snapshot.ValuationAt))
                    continue;
                hasLive = true;
                break;
            }
            if (hasLive) { seen.Add(curve); active.Add(curve); }
        }
        return active.ToImmutable();
    }

    public override SideSchedule GenerateSchedule() => ScheduleCache.GetValue(this, static side => side.BuildSchedule());

    private IsoCongestionSideSchedule BuildSchedule()
    {
        var plans = ImmutableArray.CreateBuilder<IsoCongestionPeriodPlan>(Periods.Length);
        for (var i = 0; i < Periods.Length; i++)
        {
            var term = Periods[i];
            var hours = TouGrid.CompileHours(term.DeliveryFrom, term.DeliveryTo, Clock);
            if (hours.IsEmpty)
                throw new MarketDataException("iso_ftr_period",
                    $"Settlement period {term.DeliveryFrom:yyyy-MM-dd} to {term.DeliveryTo:yyyy-MM-dd} contains zero eligible TOU hours.");
            var deliveries = hours.Select(h => h.Delivery).ToImmutableArray();
            var valueTerm = new ValueSideTerm(
                i, ComponentKind.Payment, hours[0].Start, hours[^1].End, term.PaymentAt,
                new SidePaymentKey(Id, i, term.PaymentAt, Currency), term.ForwardCurve);
            var row = new ScheduleRow(new ValueScheduleRow(Id, Currency, UnitQuantity, valueTerm, Implementation));
            plans.Add(new IsoCongestionPeriodPlan(i, term, hours, deliveries, row));
        }
        return new IsoCongestionSideSchedule(
            Id, Currency, UnitQuantity, Implementation, plans.ToImmutable(),
            Dependencies, DependenciesAt, Evaluate);
    }

    public override SideValuation PV(SideValuationContext context) => Evaluate(context);

    private IsoCongestionSideValuation Evaluate(SideValuationContext context)
    {
        if (context is null)
            throw new MarketDataException("side_context", "Supply an explicit side valuation context.");

        var schedule = (IsoCongestionSideSchedule)GenerateSchedule();
        var snapshot = context.Snapshot;
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;
        var rule = ActualRule.ToIntervalActualRule(Clock);

        var srcAll = MarketBinding?.SourceActuals ?? [];
        var sinkAll = MarketBinding?.SinkActuals ?? [];
        if (srcAll.Any(a => a.KnownAt > knownAt) || sinkAll.Any(a => a.KnownAt > knownAt))
            throw new MarketDataException("iso_ftr_actual", "Captured DA actual prices must be known at or before the active knowledge cutoff.");

        var srcByStart = IsoNodeCongestionSide.IndexActuals(srcAll, maxKnownAt: null);
        var sinkByStart = IsoNodeCongestionSide.IndexActuals(sinkAll, maxKnownAt: null);

        var periodResults = new (IsoCongestionPeriodPlan Plan, ExactMoney Amount, ExactUnitPrice MeanRate, bool HasProjected, int Settled, int Unsettled)[schedule.Plans.Length];
        var undueKeys = ImmutableArray.CreateBuilder<SidePaymentKey>();
        var totalSettled = 0;
        var totalUnsettled = 0;
        var oneMwh = new Quantity(One, EnergyQuantity);

        for (var i = 0; i < schedule.Plans.Length; i++)
        {
            var plan = schedule.Plans[i];
            var spreadActuals = new List<IntervalActual>();
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (srcByStart.TryGetValue(interval.Start, out var src) && sinkByStart.TryGetValue(interval.Start, out var sink))
                {
                    var diff = sink.Price.Value - src.Price.Value;
                    var signedSpread = CongestionPayoffSign == 1 ? diff : -diff;
                    var spreadKnownAt = src.KnownAt > sink.KnownAt ? src.KnownAt : sink.KnownAt;
                    spreadActuals.Add(new IntervalActual(
                        interval.Start, interval.End, new UnitPrice(signedSpread, EnergyPriceUnit),
                        spreadKnownAt, sink.BatchId, sink.Revision));
                }
            }

            var hasLiveNeeded = false;
            var spreadByStart = spreadActuals.ToDictionary(a => a.Start);
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (snapshot.ValuationAt >= interval.End) continue;
                if (spreadByStart.TryGetValue(interval.Start, out var act) && IsoNodeCongestionSide.IsEligibleActual(rule, act, interval, snapshot.ValuationAt))
                    continue;
                hasLiveNeeded = true;
                break;
            }

            var forwards = new Dictionary<DateTimeOffset, IntervalPrice>(hasLiveNeeded ? plan.DeliveryIntervals.Length : 0);
            if (hasLiveNeeded)
            {
                var curvePrice = context.ExactPrice(plan.Term.ForwardCurve!.Value);
                if (curvePrice.Unit != EnergyPriceUnit)
                    throw new MarketDataException("iso_ftr_unit_mismatch",
                        "Path-spread forward curve price unit must match the ISO market currency and energy unit with multiplier 1.");
                foreach (var interval in plan.DeliveryIntervals)
                    forwards[interval.Start] = new IntervalPrice(interval, curvePrice, []);
            }

            var resolutions = IntervalPricing.Resolve(
                plan.DeliveryIntervals, EnergyPriceUnit, forwards, spreadActuals, rule, snapshot.ValuationAt, knownAt);

            var periodCash = ExactMoney.Zero(Currency);
            var settled = 0;
            var unsettled = 0;
            foreach (var res in resolutions)
            {
                if (res.State == IntervalPriceState.Unresolved || res.Price is null)
                    throw new MarketDataException("iso_ftr_unresolved_interval",
                        $"Ended delivery hour starting {res.Start:O} has no paired source/sink DA actuals yet.");
                if (res.State == IntervalPriceState.Actual) settled++;
                else unsettled++;
                // Path-spread forward curves are quoted directly in signed payoff units; spreadActuals already carry CongestionPayoffSign.
                periodCash = periodCash.Add(res.Price.ExactTimes(oneMwh));
            }

            if (PaymentDatePolicy.IsOverdue(plan.Term.PaymentAt, snapshot.ValuationAt) && unsettled > 0)
                throw new MarketDataException("side_payment_due", "Overdue FTR settlement period still has unsettled delivery hours.");

            if (!PaymentDatePolicy.IsDue(plan.Term.PaymentAt, snapshot.ValuationAt))
                undueKeys.Add(plan.Row.Key);

            var meanRate = ExactUnitPrice.FromFraction(periodCash.Ratio.Numerator, periodCash.Ratio.Denominator * plan.DeliveryIntervals.Length, EnergyPriceUnit);
            periodResults[i] = (plan, periodCash, meanRate, unsettled > 0, settled, unsettled);
            totalSettled += settled;
            totalUnsettled += unsettled;
        }

        var factors = undueKeys.Count == 0
            ? ImmutableDictionary<SidePaymentKey, SidePaymentFactor>.Empty
            : SidePaymentSchedule.ResolveFactors(context.Discounting, snapshot, undueKeys.ToImmutable());

        var rows = ImmutableArray.CreateBuilder<ScheduleRowValue>(periodResults.Length);
        foreach (var item in periodResults)
        {
            var factor = factors.GetValueOrDefault(item.Plan.Row.Key);
            var pv = factor is null ? item.Amount : item.Amount.Scale(factor.DiscountFactor);
            rows.Add(new ScheduleRowValue(
                Id, null, ComponentKind.Payment, null, ExactQuantity.FromQuantity(UnitQuantity),
                VolumeState.Contractual, null, [], [],
                [new(ExactQuantity.FromQuantity(UnitQuantity), item.MeanRate,
                    item.HasProjected ? RowPriceState.Projected : RowPriceState.Actual,
                    item.Plan.Term.ForwardCurve?.Curve, null, One, null)],
                item.Amount, One, Implementation, item.Plan.Term.PaymentAt, factor, pv, null, null,
                ValueCoverage.UnpaidCashPresentValue, null)
            { Row = item.Plan.Row });
        }

        return new IsoCongestionSideValuation(schedule, context, rows.ToImmutable(), totalSettled, totalUnsettled);
    }
}

[EconomicDefinition("iso_ftr_acquisition_side_v1")]
public sealed record IsoFtrAcquisitionSide : Side
{
    public const string Implementation = "iso_ftr_acquisition_cost_v1";
    private static readonly ExactDecimal One = ExactDecimal.Parse("1");
    private static readonly ConditionalWeakTable<IsoFtrAcquisitionSide, SidePaymentSchedule> ScheduleCache = new();

    [IdentityField] public ReferenceKey IsoMarketKey { get; }
    [IdentityField] public string IsoMarketCode { get; }
    [IdentityField] public IsoFtrBillingSchedulePolicy BillingSchedulePolicy { get; }
    [IdentityField] public IsoPriceUnitBasis PriceUnitBasis { get; }
    [IdentityField] public UnitPrice AcquisitionPrice { get; }
    [IdentityField] public ReferenceKey PowerQuantity { get; }
    [IdentityField] public ReferenceKey Currency { get; }
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public ImmutableArray<IsoFtrAcquisitionInstallment> Installments { get; }

    public Quantity UnitQuantity { get; }
    public override ImmutableArray<CurveRequest> Dependencies => [];

    public IsoFtrAcquisitionSide(
        Guid id,
        IsoMarketContract market,
        IsoFtrBillingSchedulePolicy billingSchedulePolicy,
        IsoPriceUnitBasis priceUnitBasis,
        UnitPrice acquisitionPrice,
        ImmutableArray<IsoFtrAcquisitionInstallment> installments,
        SideCalendarPolicy calendarPolicy,
        DateOnly? deliveryFrom = null,
        DateOnly? deliveryTo = null)
        : base(id, calendarPolicy)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(acquisitionPrice);
        if (!Enum.IsDefined(billingSchedulePolicy))
            throw new MarketDataException("iso_ftr_billing_schedule", "Choose a supported ISO FTR billing schedule policy.");
        if (!Enum.IsDefined(priceUnitBasis))
            throw new MarketDataException("iso_price_unit_basis", "Choose a supported explicit price unit basis.");
        if (acquisitionPrice.Unit.Currency != market.Currency ||
            acquisitionPrice.Unit.Quantity != market.PowerQuantity ||
            acquisitionPrice.Unit.Multiplier != One)
            throw new MarketDataException("iso_ftr_acquisition",
                "FTR acquisition price must be stated in the ISO market's exact currency per MW with multiplier 1.");
        if (installments.IsDefaultOrEmpty || installments.Length > 1200 || installments.Any(i => i is null))
            throw new MarketDataException("iso_ftr_acquisition", "Supply 1 to 1,200 explicit acquisition installments.");

        var termFrom = deliveryFrom ?? installments[0].DeliveryFrom;
        var termTo = deliveryTo ?? installments[^1].DeliveryTo;
        if (termTo <= termFrom || termFrom.Year < 2000 || termTo.Year > 2100)
            throw new MarketDataException("iso_ftr_acquisition", "Acquisition delivery window must be ordered within 2000–2100.");

        if (billingSchedulePolicy is IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice or IsoFtrBillingSchedulePolicy.SecondaryBilateral)
        {
            if (installments.Length != 1 || installments[0].DeliveryFrom != termFrom || installments[0].DeliveryTo != termTo)
                throw new MarketDataException("iso_ftr_acquisition", "Upfront and secondary bilateral billing requires one installment covering the full delivery term.");
        }

        var weightSum = installments[0].Allocation;
        if (billingSchedulePolicy == IsoFtrBillingSchedulePolicy.ProRataDailyInstallment)
        {
            if (installments[0].DeliveryFrom < termFrom || installments[^1].DeliveryTo > termTo)
                throw new MarketDataException("iso_ftr_acquisition", "Daily acquisition installments must stay within the contract delivery window.");
            for (var i = 1; i < installments.Length; i++)
            {
                if (installments[i - 1].DeliveryTo > installments[i].DeliveryFrom)
                    throw new MarketDataException("iso_ftr_acquisition", "Daily acquisition installments must be strictly ordered without overlap.");
                weightSum = weightSum.Add(installments[i].Allocation);
            }
        }
        else
        {
            if (installments[0].DeliveryFrom != termFrom || installments[^1].DeliveryTo != termTo)
                throw new MarketDataException("iso_ftr_acquisition", "Acquisition installments must cover the exact contract delivery window.");
            for (var i = 1; i < installments.Length; i++)
            {
                if (installments[i - 1].DeliveryTo != installments[i].DeliveryFrom)
                    throw new MarketDataException("iso_ftr_acquisition", "Acquisition installments must cover contiguous delivery windows.");
                weightSum = weightSum.Add(installments[i].Allocation);
            }
        }
        if (weightSum != ExactRatio.One)
            throw new MarketDataException("iso_ftr_acquisition", "Acquisition installment allocations must sum to exactly 1.");

        IsoMarketKey = new ReferenceKey(market.Reference, market.Code);
        IsoMarketCode = market.Code;
        BillingSchedulePolicy = billingSchedulePolicy;
        PriceUnitBasis = priceUnitBasis;
        AcquisitionPrice = acquisitionPrice;
        PowerQuantity = market.PowerQuantity;
        Currency = market.Currency;
        DeliveryFrom = termFrom;
        DeliveryTo = termTo;
        Installments = installments;
        UnitQuantity = new Quantity(One, PowerQuantity);
    }

    public static ImmutableArray<IsoFtrAcquisitionInstallment> BuildProRataMonthlyInstallments(
        IsoMarketContract market,
        DateOnly deliveryFrom,
        DateOnly deliveryTo,
        PowerClock clock,
        TimeOfUse touMask,
        DateOnly[] holidays,
        int paymentLagDays)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(touMask);
        ArgumentNullException.ThrowIfNull(holidays);
        if (deliveryTo <= deliveryFrom || paymentLagDays is < 0 or > 90)
            throw new MarketDataException("iso_ftr_acquisition", "Supply an ordered delivery window and payment lag 0–90 days.");

        var windows = new List<(DateOnly From, DateOnly To, int Hours)>();
        var cursor = deliveryFrom;
        var totalHours = 0;
        while (cursor < deliveryTo)
        {
            var nextMonthStart = new DateOnly(cursor.Year, cursor.Month, 1).AddMonths(1);
            var end = nextMonthStart < deliveryTo ? nextMonthStart : deliveryTo;
            var hrs = market.CountEligibleTouHours(cursor, end, clock, touMask, holidays);
            if (hrs <= 0)
                throw new MarketDataException("iso_ftr_acquisition",
                    $"Monthly installment {cursor:yyyy-MM-dd} to {end:yyyy-MM-dd} has zero eligible TOU hours.");
            windows.Add((cursor, end, hrs));
            totalHours += hrs;
            cursor = end;
        }

        return [..windows.Select(w => new IsoFtrAcquisitionInstallment(
            w.From, w.To,
            new DateTimeOffset(w.To.AddDays(paymentLagDays).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
            new ExactRatio(w.Hours, totalHours)))];
    }

    public static ImmutableArray<IsoFtrAcquisitionInstallment> BuildProRataDailyInstallments(
        IsoMarketContract market,
        DateOnly deliveryFrom,
        DateOnly deliveryTo,
        PowerClock clock,
        TimeOfUse touMask,
        DateOnly[] holidays,
        int paymentLagDays)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(touMask);
        ArgumentNullException.ThrowIfNull(holidays);
        if (deliveryTo <= deliveryFrom || paymentLagDays is < 0 or > 90)
            throw new MarketDataException("iso_ftr_acquisition", "Supply an ordered delivery window and payment lag 0–90 days.");

        var days = new List<(DateOnly Day, int Hours)>();
        var totalHours = 0;
        for (var d = deliveryFrom; d < deliveryTo; d = d.AddDays(1))
        {
            var hrs = market.CountEligibleTouHours(d, d.AddDays(1), clock, touMask, holidays);
            if (hrs <= 0) continue;
            days.Add((d, hrs));
            totalHours += hrs;
        }
        if (days.Count == 0 || totalHours <= 0)
            throw new MarketDataException("iso_ftr_acquisition",
                $"Delivery term {deliveryFrom:yyyy-MM-dd} to {deliveryTo:yyyy-MM-dd} contains zero eligible TOU hours.");
        if (days.Count > 1200)
            throw new MarketDataException("iso_ftr_acquisition",
                "Daily pro-rata acquisition schedule exceeds the 1,200-installment limit.");

        return [..days.Select(w => new IsoFtrAcquisitionInstallment(
            w.Day, w.Day.AddDays(1),
            new DateTimeOffset(w.Day.AddDays(1 + paymentLagDays).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
            new ExactRatio(w.Hours, totalHours)))];
    }

    public static UnitPrice ConvertToTotalPerMwPrice(
        IsoMarketContract market,
        ExactDecimal enteredPrice,
        IsoPriceUnitBasis priceUnitBasis,
        DateOnly deliveryFrom,
        DateOnly deliveryTo,
        PowerClock clock,
        TimeOfUse touMask,
        DateOnly[] holidays)
    {
        ArgumentNullException.ThrowIfNull(market);
        var mwUnit = new PriceUnit(market.Currency, market.PowerQuantity, One);
        var eligibleHours = market.CountEligibleTouHours(deliveryFrom, deliveryTo, clock, touMask, holidays);
        var calendarDays = deliveryTo.DayNumber - deliveryFrom.DayNumber;
        if (eligibleHours <= 0 || calendarDays <= 0)
            throw new MarketDataException("iso_ftr_acquisition", "Delivery term must contain positive calendar days and eligible TOU hours.");

        var totalPerMw = priceUnitBasis switch
        {
            IsoPriceUnitBasis.PerMwPeriod => enteredPrice,
            IsoPriceUnitBasis.PerMwHour => enteredPrice * ExactDecimal.Parse(eligibleHours.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            IsoPriceUnitBasis.PerMwCalendarDay => enteredPrice * ExactDecimal.Parse(calendarDays.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            _ => throw new MarketDataException("iso_price_unit_basis", "Unsupported price unit basis.")
        };
        return new UnitPrice(totalPerMw, mwUnit);
    }

    public override SideSchedule GenerateSchedule() => ScheduleCache.GetValue(this, static side => side.BuildSchedule());

    private SidePaymentSchedule BuildSchedule()
    {
        var flat = new FlatPrice(AcquisitionPrice);
        var rows = Installments.Select((inst, n) =>
        {
            var primitive = new ScheduleRow(
                Id, inst.DeliveryFrom, inst.DeliveryTo, inst.PaymentAt, Currency, UnitQuantity,
                null, null, null,
                [new SchedulePriceTerm(One, flat, inst.DeliveryFrom)],
                Implementation,
                [new FloatingObservationApplication(inst.DeliveryFrom, inst.DeliveryTo, 0, One, Implementation)],
                Implementation);
            return new ScheduleRow(primitive, Id, n, new ExactQuantity(inst.Allocation.Numerator, inst.Allocation.Denominator, PowerQuantity));
        }).ToImmutableArray();
        return new SidePaymentSchedule(Id, Currency, UnitQuantity, Implementation, rows);
    }

    public override SideValuation PV(SideValuationContext context) =>
        SideValuationContext.EvaluatePaymentSide(context, this, GenerateSchedule());
}
