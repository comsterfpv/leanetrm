using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.MarketData.Iso.Ftr;

[EconomicDefinition("iso_arr_period_term_v1")]
public sealed record IsoArrPeriodTerm
{
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public DateTimeOffset PaymentAt { get; }

    public IsoArrPeriodTerm(DateOnly deliveryFrom, DateOnly deliveryTo, DateTimeOffset paymentAt)
    {
        if (deliveryTo <= deliveryFrom || deliveryFrom.Year < 2000 || deliveryTo.Year > 2100)
            throw new MarketDataException("iso_arr_period", "ARR settlement periods must be ordered within 2000–2100.");
        if (!TradingInstant.IsSupported(paymentAt))
            throw new MarketDataException("iso_arr_period", "Supply an explicit supported UTC payment date for each ARR period.");
        DeliveryFrom = deliveryFrom;
        DeliveryTo = deliveryTo;
        PaymentAt = paymentAt;
    }
}

[EconomicDefinition("iso_arr_clearing_binding_v1")]
public sealed record IsoArrClearingBinding
{
    [IdentityField] public Guid AuctionId { get; }
    [IdentityField] public Guid SourceMarkId { get; }
    [IdentityField] public Guid SinkMarkId { get; }
    [IdentityField] public ExactUnitPrice NormalizedPathHourlyRate { get; }
    [IdentityField] public DateTimeOffset ClearingKnownAt { get; }

    private IsoArrClearingBinding(
        Guid auctionId,
        Guid sourceMarkId,
        Guid sinkMarkId,
        ExactUnitPrice normalizedPathHourlyRate,
        DateTimeOffset clearingKnownAt)
    {
        AuctionId = auctionId;
        SourceMarkId = sourceMarkId;
        SinkMarkId = sinkMarkId;
        NormalizedPathHourlyRate = normalizedPathHourlyRate;
        ClearingKnownAt = clearingKnownAt;
    }

    public static IsoArrClearingBinding FromNodalAuctionMarks(
        IsoMarketContract market,
        IsoAuctionDefinition auction,
        IsoAuctionClearingPrice sourceMark,
        IsoAuctionClearingPrice sinkMark,
        PowerClock clock,
        TimeOfUse touMask,
        DateOnly[] holidays,
        PriceUnit energyPriceUnit,
        DateTimeOffset clearingKnownAt)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(auction);
        ArgumentNullException.ThrowIfNull(sourceMark);
        ArgumentNullException.ThrowIfNull(sinkMark);
        if (!TradingInstant.IsSupported(clearingKnownAt))
            throw new MarketDataException("iso_arr_clearing", "Supply an explicit UTC knowledge instant for the linked FTR auction clearing marks.");

        var pathRate = IsoAuctionMarkNormalizer.ComputeObligationPathClearingRate(
            market, sourceMark, sinkMark, auction, clock, touMask, holidays, energyPriceUnit);
        return new IsoArrClearingBinding(auction.Id, sourceMark.Id, sinkMark.Id, pathRate, clearingKnownAt);
    }

    public static IsoArrClearingBinding FromNormalizedHourlyRate(
        Guid auctionId,
        Guid sourceMarkId,
        Guid sinkMarkId,
        ExactUnitPrice normalizedPathHourlyRate,
        DateTimeOffset clearingKnownAt)
    {
        ArgumentNullException.ThrowIfNull(normalizedPathHourlyRate);
        if (auctionId == Guid.Empty || sourceMarkId == Guid.Empty || sinkMarkId == Guid.Empty)
            throw new MarketDataException("iso_arr_clearing", "Linked ARR auction and nodal clearing mark identities must be non-empty.");
        if (!TradingInstant.IsSupported(clearingKnownAt))
            throw new MarketDataException("iso_arr_clearing", "Supply an explicit UTC knowledge instant for the linked FTR auction clearing marks.");
        return new IsoArrClearingBinding(auctionId, sourceMarkId, sinkMarkId, normalizedPathHourlyRate, clearingKnownAt);
    }
}

internal sealed record IsoArrPeriodPlan(
    int Ordinal,
    IsoArrPeriodTerm Term,
    int EligibleHours,
    ScheduleRow Row);

public sealed record IsoArrSideSchedule : SideSchedule
{
    internal ImmutableArray<IsoArrPeriodPlan> Plans { get; }
    private readonly Func<SideValuationContext, SideValuation> evaluator;

    public override ImmutableArray<CurveRequest> Dependencies => [];
    public override IReadOnlyList<ScheduleRow> Rows { get; }
    public int TotalEligibleHours => Plans.Sum(p => p.EligibleHours);

    internal IsoArrSideSchedule(
        Guid sideId,
        ReferenceKey currency,
        Quantity unitQuantity,
        string implementation,
        ImmutableArray<IsoArrPeriodPlan> plans,
        Func<SideValuationContext, SideValuation> evaluator)
        : base(sideId, currency, unitQuantity, implementation)
    {
        Plans = plans;
        this.evaluator = evaluator;
        Rows = [..plans.Select(p => p.Row)];
    }

    public override ImmutableArray<CurveRequest> DependenciesAt(MarketSnapshot snapshot)
    {
        if (snapshot is null || !TradingInstant.IsSupported(snapshot.ValuationAt))
            throw new MarketDataException("side_context", "An explicit supported valuation snapshot is required.");
        return [];
    }

    public override SideValuation Evaluate(SideValuationContext context) => evaluator(context);
}

public sealed record IsoArrSideValuation : SideValuation
{
    public ImmutableArray<ScheduleRowValue> Rows { get; }
    public int TotalHours { get; }

    internal IsoArrSideValuation(
        IsoArrSideSchedule schedule,
        SideValuationContext context,
        ImmutableArray<ScheduleRowValue> rows,
        int totalHours)
        : base(schedule, context, rows.Select(r => r.RequirePresentValue()).Aggregate((a, b) => a.Add(b)))
    {
        Rows = rows;
        TotalHours = totalHours;
    }

    public override SideScheduleSnapshot InspectSchedule(string manifest, ExactDecimal scale, SignedRatio coefficient, Func<DateOnly, DateTimeOffset> boundary) =>
        SideScheduleSnapshot.FromRows(this, Rows, manifest, scale, coefficient, boundary);
}

[EconomicDefinition("iso_arr_side_v1")]
public sealed record IsoArrSide : Side
{
    public const string Implementation = "iso_arr_side_v1";
    private static readonly ExactDecimal One = ExactDecimal.Parse("1");
    private static readonly ConditionalWeakTable<IsoArrSide, IsoArrSideSchedule> ScheduleCache = new();

    [IdentityField] public ReferenceKey IsoMarketKey { get; }
    [IdentityField] public string IsoMarketCode { get; }
    [IdentityField] public Guid SourceNodeId { get; }
    [IdentityField] public Guid SinkNodeId { get; }
    [IdentityField] public string TouClassCode { get; }
    [IdentityField] public IsoFtrTouGridTerm TouGrid { get; }
    [IdentityField] public string StageCode { get; }
    [IdentityField] public Guid LinkedAuctionId { get; }
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public ReferenceKey Currency { get; }
    [IdentityField] public ReferenceKey PowerQuantity { get; }
    [IdentityField] public ReferenceKey EnergyQuantity { get; }
    [IdentityField] public ImmutableArray<IsoArrPeriodTerm> Periods { get; }

    public Quantity UnitQuantity { get; }
    public PriceUnit EnergyPriceUnit { get; }
    public PowerClock Clock { get; }
    public IsoArrClearingBinding? ClearingBinding { get; }

    public override DefinitionIdentity? PricingBindingIdentity =>
        ClearingBinding is null ? null : DefinitionIdentity.For(ClearingBinding);

    public override ImmutableArray<CurveRequest> Dependencies => [];

    public IsoArrSide(
        Guid id,
        IsoMarketContract market,
        Guid sourceNodeId,
        Guid sinkNodeId,
        string touClassCode,
        IsoFtrTouGridTerm touGrid,
        PowerClock clock,
        string stageCode,
        Guid linkedAuctionId,
        ImmutableArray<IsoArrPeriodTerm> periods,
        SideCalendarPolicy calendarPolicy,
        IsoArrClearingBinding? clearingBinding = null)
        : base(id, calendarPolicy)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(touGrid);
        ArgumentNullException.ThrowIfNull(clock);

        if (sourceNodeId == Guid.Empty || sinkNodeId == Guid.Empty || sourceNodeId == sinkNodeId)
            throw new MarketDataException("iso_arr_path", "ARR source and sink nodes must be distinct non-empty identities.");
        if (string.IsNullOrWhiteSpace(touClassCode) || touClassCode.Length > 64)
            throw new MarketDataException("iso_arr_terms", "Supply an explicit ISO TOU class code.");
        if (string.IsNullOrWhiteSpace(stageCode) || stageCode.Length > 32)
            throw new MarketDataException("iso_arr_terms", "Supply an explicit ARR allocation stage code (e.g. stage_1a, stage_1b, stage_2).");
        if (linkedAuctionId == Guid.Empty)
            throw new MarketDataException("iso_arr_terms", "ARR entitlements must reference an exact ISO FTR auction identity.");
        if (clock.Fingerprint != touGrid.ClockFingerprint)
            throw new MarketDataException("iso_ftr_clock", "Market clock must match the pinned TOU grid fingerprint.");
        if (periods.IsDefaultOrEmpty)
            throw new MarketDataException("iso_arr_period", "At least one ARR settlement period is required.");
        for (var i = 0; i < periods.Length; i++)
        {
            if (periods[i] is null)
                throw new MarketDataException("iso_arr_period", "ARR settlement period cannot be null.");
            if (i > 0 && periods[i].DeliveryFrom != periods[i - 1].DeliveryTo)
                throw new MarketDataException("iso_arr_period", "ARR settlement periods must be contiguous and ordered.");
        }

        IsoMarketKey = new ReferenceKey(market.Reference, market.Code);
        IsoMarketCode = market.Code;
        SourceNodeId = sourceNodeId;
        SinkNodeId = sinkNodeId;
        TouClassCode = touClassCode;
        TouGrid = touGrid;
        StageCode = stageCode.Trim();
        LinkedAuctionId = linkedAuctionId;
        DeliveryFrom = periods[0].DeliveryFrom;
        DeliveryTo = periods[^1].DeliveryTo;
        Currency = market.Currency;
        PowerQuantity = market.PowerQuantity;
        EnergyQuantity = market.EnergyQuantity;
        Periods = periods;
        UnitQuantity = new Quantity(One, PowerQuantity);
        EnergyPriceUnit = new PriceUnit(Currency, EnergyQuantity, One);
        Clock = clock;
        ClearingBinding = clearingBinding;

        if (clearingBinding is not null)
        {
            if (clearingBinding.AuctionId != linkedAuctionId)
                throw new MarketDataException("iso_arr_clearing", "ARR clearing binding auction must match the ARR's linked auction.");
            if (clearingBinding.NormalizedPathHourlyRate.Unit != EnergyPriceUnit)
                throw new MarketDataException("iso_arr_clearing", "ARR clearing rate unit must match the ISO market currency and energy unit.");
        }
    }

    public override ImmutableArray<CurveRequest> DependenciesAt(MarketSnapshot snapshot)
    {
        if (snapshot is null || !TradingInstant.IsSupported(snapshot.ValuationAt))
            throw new MarketDataException("side_context", "An explicit supported valuation snapshot is required.");
        return [];
    }

    public override SideSchedule GenerateSchedule() =>
        ScheduleCache.GetValue(this, static side => side.BuildSchedule());

    private IsoArrSideSchedule BuildSchedule()
    {
        var plans = ImmutableArray.CreateBuilder<IsoArrPeriodPlan>(Periods.Length);
        for (var i = 0; i < Periods.Length; i++)
        {
            var term = Periods[i];
            var hours = TouGrid.CompileHours(term.DeliveryFrom, term.DeliveryTo, Clock);
            if (hours.IsEmpty)
                throw new MarketDataException("iso_arr_period",
                    $"ARR period {term.DeliveryFrom:yyyy-MM-dd} to {term.DeliveryTo:yyyy-MM-dd} contains zero eligible TOU hours.");
            var valueTerm = new ValueSideTerm(
                i, ComponentKind.Payment, hours[0].Start, hours[^1].End, term.PaymentAt,
                new SidePaymentKey(Id, i, term.PaymentAt, Currency), null);
            var row = new ScheduleRow(new ValueScheduleRow(Id, Currency, UnitQuantity, valueTerm, Implementation));
            plans.Add(new IsoArrPeriodPlan(i, term, hours.Length, row));
        }
        return new IsoArrSideSchedule(Id, Currency, UnitQuantity, Implementation, plans.ToImmutable(), Evaluate);
    }

    public override SideValuation PV(SideValuationContext context) => Evaluate(context);

    private IsoArrSideValuation Evaluate(SideValuationContext context)
    {
        if (context is null)
            throw new MarketDataException("side_context", "Supply an explicit side valuation context.");

        var snapshot = context.Snapshot;
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;
        if (ClearingBinding is null)
            throw new MarketDataException("iso_arr_clearing_missing",
                "ARR valuation requires certified linked ISO FTR auction clearing prices.");
        if (ClearingBinding.ClearingKnownAt > knownAt)
            throw new MarketDataException("iso_arr_clearing_missing",
                "Linked ISO FTR auction clearing prices are not yet known at the active knowledge cutoff.");

        var schedule = (IsoArrSideSchedule)GenerateSchedule();
        var undueKeys = ImmutableArray.CreateBuilder<SidePaymentKey>();
        foreach (var plan in schedule.Plans)
        {
            if (!PaymentDatePolicy.IsDue(plan.Term.PaymentAt, snapshot.ValuationAt))
                undueKeys.Add(plan.Row.Key);
        }
        var factors = undueKeys.Count == 0
            ? ImmutableDictionary<SidePaymentKey, SidePaymentFactor>.Empty
            : SidePaymentSchedule.ResolveFactors(context.Discounting, snapshot, undueKeys.ToImmutable());

        var rows = ImmutableArray.CreateBuilder<ScheduleRowValue>(schedule.Plans.Length);
        var totalHours = 0;
        foreach (var plan in schedule.Plans)
        {
            totalHours += plan.EligibleHours;
            var amount = IsoAuctionMarkNormalizer.ComputePeriodValue(
                ClearingBinding.NormalizedPathHourlyRate, plan.EligibleHours, One);
            var factor = factors.GetValueOrDefault(plan.Row.Key);
            var pv = factor is null ? amount : amount.Scale(factor.DiscountFactor);
            rows.Add(new ScheduleRowValue(
                Id, null, ComponentKind.Payment, null, ExactQuantity.FromQuantity(UnitQuantity),
                VolumeState.Contractual, null, [], [],
                [new(ExactQuantity.FromQuantity(UnitQuantity), ClearingBinding.NormalizedPathHourlyRate,
                    RowPriceState.Actual, null, null, One, null)],
                amount, One, Implementation, plan.Term.PaymentAt, factor, pv, null, null,
                ValueCoverage.UnpaidCashPresentValue, null)
            { Row = plan.Row });
        }

        return new IsoArrSideValuation(schedule, context, rows.ToImmutable(), totalHours);
    }
}

[EconomicDefinition("iso_arr_v1")]
public sealed record IsoArrInstrument : SidedInstrument
{
    public const string ModelVersion = "iso_arr_pv_v1";
    private static readonly ExactDecimal PlusOne = ExactDecimal.Parse("1");

    public IsoArrSide ArrSide { get; }
    public ReferenceKey IsoMarketKey => ArrSide.IsoMarketKey;
    public string IsoMarketCode => ArrSide.IsoMarketCode;
    public Guid SourceNodeId => ArrSide.SourceNodeId;
    public Guid SinkNodeId => ArrSide.SinkNodeId;
    public string TouClassCode => ArrSide.TouClassCode;
    public string StageCode => ArrSide.StageCode;
    public Guid LinkedAuctionId => ArrSide.LinkedAuctionId;
    public DateOnly DeliveryFrom => ArrSide.DeliveryFrom;
    public DateOnly DeliveryTo => ArrSide.DeliveryTo;

    public override ReferenceKey Currency => ArrSide.Currency;
    public override Quantity UnitQuantity => ArrSide.UnitQuantity;
    public override bool SupportsQuantityScaling => true;
    internal override bool SupportsSettlement => false;

    public IsoArrInstrument(Guid id, IsoArrSide arrSide)
        : base(id, [new(arrSide ?? throw new ArgumentNullException(nameof(arrSide)), PlusOne)])
    {
        ArrSide = arrSide;
    }

    public override UnitPricingContract Declare(UnitValuationContext context) =>
        new(Id, ModelVersion, DependenciesAt(context.Snapshot), UnitQuantity.Specification, Currency)
        {
            Time = ValuationTimeDependency.Pinned,
        };
}

public sealed record IsoArrConversionReceipt(
    Guid ArrAllocationId,
    ExactDecimal AllocatedMw,
    ExactDecimal PreviouslyConvertedMw,
    ExactDecimal ConvertedMw,
    ExactDecimal TotalConvertedMw,
    ExactDecimal RemainingCashArrMw,
    ExactDecimal LinkedFtrObligationMw);

public static class IsoArrConversion
{
    public static IsoArrConversionReceipt ValidateAndPlan(
        Guid arrAllocationId,
        ExactDecimal allocatedMw,
        ExactDecimal previouslyConvertedMw,
        ExactDecimal requestedConvertMw)
    {
        if (arrAllocationId == Guid.Empty)
            throw new MarketDataException("iso_arr_conversion", "Specify an exact ARR allocation identity.");
        if (allocatedMw.CompareTo(default) <= 0)
            throw new MarketDataException("iso_arr_allocation", "Allocated ARR MW must be strictly positive.");
        if (previouslyConvertedMw.CompareTo(default) < 0 || previouslyConvertedMw.CompareTo(allocatedMw) > 0)
            throw new MarketDataException("iso_arr_over_conversion", "Previously converted ARR MW exceeds allocated ARR MW.");
        if (requestedConvertMw.CompareTo(default) <= 0)
            throw new MarketDataException("iso_arr_conversion_quantity", "Self-schedule conversion MW must be strictly positive.");

        var unconverted = allocatedMw - previouslyConvertedMw;
        if (requestedConvertMw.CompareTo(unconverted) > 0)
            throw new MarketDataException("iso_arr_over_conversion",
                $"Requested conversion of {requestedConvertMw} MW exceeds unconverted ARR balance of {unconverted} MW.");

        var totalConverted = previouslyConvertedMw + requestedConvertMw;
        var remainingCash = allocatedMw - totalConverted;
        if (remainingCash + totalConverted != allocatedMw)
            throw new MarketDataException("iso_arr_conservation", "ARR conversion MW conservation failed.");

        return new IsoArrConversionReceipt(
            arrAllocationId, allocatedMw, previouslyConvertedMw,
            requestedConvertMw, totalConverted, remainingCash, requestedConvertMw);
    }
}
