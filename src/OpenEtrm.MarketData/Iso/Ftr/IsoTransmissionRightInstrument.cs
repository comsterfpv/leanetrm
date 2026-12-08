using System.Collections.Immutable;
using OpenEtrm.MarketData.Calculation;
using OpenEtrm.MarketData.CustomCurves;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;

namespace OpenEtrm.MarketData.Iso.Ftr;

public sealed record IsoFtrValuationBreakdown(
    ExactMoney TargetAllocationPv,
    ExactMoney AcquisitionCostPv,
    ExactMoney NetPresentValue,
    int SettledHours,
    int UnsettledHours,
    int TotalHours,
    InstrumentValuation Valuation);

[EconomicDefinition("iso_ftr_obligation_v1")]
public sealed record IsoTransmissionRightInstrument : SidedInstrument
{
    public const string ModelVersion = "iso_ftr_obligation_pv_v1";
    public const string OptionModelVersion = "iso_ftr_option_pv_v1";
    private static readonly ExactDecimal PlusOne = ExactDecimal.Parse("1");
    private static readonly ExactDecimal MinusOne = ExactDecimal.Parse("-1");

    public ReferenceKey IsoMarketKey { get; }
    public string IsoMarketCode { get; }
    public Guid SourceNodeId { get; }
    public Guid SinkNodeId { get; }
    public string TouClassCode { get; }
    public DateOnly DeliveryFrom { get; }
    public DateOnly DeliveryTo { get; }
    public IsoFtrRightKind RightKind { get; }
    public IsoFtrValuationPolicy? ValuationPolicy { get; }
    public IsoFtrOptionValuationPolicy? OptionValuationPolicy { get; }
    public IsoFtrOptionSettlementPolicy? OptionSettlementPolicy { get; }
    public IsoFtrSettlementMeasure SettlementMeasure { get; }
    public int CongestionPayoffSign { get; }
    public IsoFtrAcquisitionSide AcquisitionSide { get; }

    public override ReferenceKey Currency => AcquisitionSide.Currency;
    public override Quantity UnitQuantity => AcquisitionSide.UnitQuantity;
    public override bool SupportsQuantityScaling => true;
    internal override bool SupportsSettlement => false;

    private IsoTransmissionRightInstrument(
        Guid id,
        ImmutableArray<SideMembership> sides,
        ReferenceKey isoMarketKey,
        string isoMarketCode,
        Guid sourceNodeId,
        Guid sinkNodeId,
        string touClassCode,
        DateOnly deliveryFrom,
        DateOnly deliveryTo,
        IsoFtrRightKind rightKind,
        IsoFtrValuationPolicy? valuationPolicy,
        IsoFtrOptionValuationPolicy? optionValuationPolicy,
        IsoFtrOptionSettlementPolicy? optionSettlementPolicy,
        IsoFtrSettlementMeasure settlementMeasure,
        int congestionPayoffSign,
        IsoFtrAcquisitionSide acquisitionSide)
        : base(id, sides)
    {
        IsoMarketKey = isoMarketKey;
        IsoMarketCode = isoMarketCode;
        SourceNodeId = sourceNodeId;
        SinkNodeId = sinkNodeId;
        TouClassCode = touClassCode;
        DeliveryFrom = deliveryFrom;
        DeliveryTo = deliveryTo;
        RightKind = rightKind;
        ValuationPolicy = valuationPolicy;
        OptionValuationPolicy = optionValuationPolicy;
        OptionSettlementPolicy = optionSettlementPolicy;
        SettlementMeasure = settlementMeasure;
        CongestionPayoffSign = congestionPayoffSign;
        AcquisitionSide = acquisitionSide;
    }

    public static IsoTransmissionRightInstrument CreateNodal(
        Guid id,
        IsoNodeCongestionSide sinkSide,
        IsoNodeCongestionSide sourceSide,
        IsoFtrAcquisitionSide acquisitionSide)
    {
        ArgumentNullException.ThrowIfNull(sinkSide);
        ArgumentNullException.ThrowIfNull(sourceSide);
        ArgumentNullException.ThrowIfNull(acquisitionSide);

        if (sinkSide.NodeId == sourceSide.NodeId)
            throw new MarketDataException("iso_ftr_path", "FTR obligation source and sink nodes must be distinct.");
        if (sinkSide.IsoMarketKey != sourceSide.IsoMarketKey ||
            sinkSide.IsoMarketCode != sourceSide.IsoMarketCode ||
            sinkSide.Currency != sourceSide.Currency ||
            sinkSide.PowerQuantity != sourceSide.PowerQuantity ||
            sinkSide.EnergyQuantity != sourceSide.EnergyQuantity ||
            sinkSide.SettlementMeasure != sourceSide.SettlementMeasure ||
            sinkSide.CongestionPayoffSign != sourceSide.CongestionPayoffSign ||
            sinkSide.TouClassCode != sourceSide.TouClassCode ||
            sinkSide.TouGrid != sourceSide.TouGrid ||
            sinkSide.ValuationPolicy != sourceSide.ValuationPolicy ||
            sinkSide.DeliveryFrom != sourceSide.DeliveryFrom ||
            sinkSide.DeliveryTo != sourceSide.DeliveryTo ||
            sinkSide.Periods.Length != sourceSide.Periods.Length)
            throw new MarketDataException("iso_ftr_composition",
                "Nodal sink and source congestion Sides must share one ISO market, currency, quantity, TOU grid, valuation policy, and settlement schedule.");
        for (var i = 0; i < sinkSide.Periods.Length; i++)
        {
            if (sinkSide.Periods[i].DeliveryFrom != sourceSide.Periods[i].DeliveryFrom ||
                sinkSide.Periods[i].DeliveryTo != sourceSide.Periods[i].DeliveryTo ||
                sinkSide.Periods[i].PaymentAt != sourceSide.Periods[i].PaymentAt)
                throw new MarketDataException("iso_ftr_composition",
                    "Nodal sink and source congestion Sides must align on every period window and payment date.");
        }
        RequireAcquisitionAlignment(sinkSide.IsoMarketKey, sinkSide.IsoMarketCode, sinkSide.Currency,
            sinkSide.PowerQuantity, sinkSide.DeliveryFrom, sinkSide.DeliveryTo, acquisitionSide);

        ImmutableArray<SideMembership> memberships =
        [
            new(sinkSide, PlusOne),
            new(sourceSide, MinusOne),
            new(acquisitionSide, MinusOne),
        ];
        return new IsoTransmissionRightInstrument(
            id, memberships, sinkSide.IsoMarketKey, sinkSide.IsoMarketCode,
            sourceSide.NodeId, sinkSide.NodeId, sinkSide.TouClassCode,
            sinkSide.DeliveryFrom, sinkSide.DeliveryTo, IsoFtrRightKind.Obligation,
            sinkSide.ValuationPolicy, null, null,
            sinkSide.SettlementMeasure, sinkSide.CongestionPayoffSign, acquisitionSide);
    }

    public static IsoTransmissionRightInstrument CreatePathSpread(
        Guid id,
        IsoPathCongestionSide pathSide,
        IsoFtrAcquisitionSide acquisitionSide)
    {
        ArgumentNullException.ThrowIfNull(pathSide);
        ArgumentNullException.ThrowIfNull(acquisitionSide);

        RequireAcquisitionAlignment(pathSide.IsoMarketKey, pathSide.IsoMarketCode, pathSide.Currency,
            pathSide.PowerQuantity, pathSide.DeliveryFrom, pathSide.DeliveryTo, acquisitionSide);

        ImmutableArray<SideMembership> memberships =
        [
            new(pathSide, PlusOne),
            new(acquisitionSide, MinusOne),
        ];
        return new IsoTransmissionRightInstrument(
            id, memberships, pathSide.IsoMarketKey, pathSide.IsoMarketCode,
            pathSide.SourceNodeId, pathSide.SinkNodeId, pathSide.TouClassCode,
            pathSide.DeliveryFrom, pathSide.DeliveryTo, IsoFtrRightKind.Obligation,
            IsoFtrValuationPolicy.PathSpreadCurve, null, null,
            pathSide.SettlementMeasure, pathSide.CongestionPayoffSign, acquisitionSide);
    }

    public static IsoTransmissionRightInstrument CreateOption(
        Guid id,
        IsoPathCongestionOptionSide optionSide,
        IsoFtrAcquisitionSide acquisitionSide)
    {
        ArgumentNullException.ThrowIfNull(optionSide);
        ArgumentNullException.ThrowIfNull(acquisitionSide);

        RequireAcquisitionAlignment(optionSide.IsoMarketKey, optionSide.IsoMarketCode, optionSide.Currency,
            optionSide.PowerQuantity, optionSide.DeliveryFrom, optionSide.DeliveryTo, acquisitionSide);

        ImmutableArray<SideMembership> memberships =
        [
            new(optionSide, PlusOne),
            new(acquisitionSide, MinusOne),
        ];
        return new IsoTransmissionRightInstrument(
            id, memberships, optionSide.IsoMarketKey, optionSide.IsoMarketCode,
            optionSide.SourceNodeId, optionSide.SinkNodeId, optionSide.TouClassCode,
            optionSide.DeliveryFrom, optionSide.DeliveryTo, IsoFtrRightKind.Option,
            null, optionSide.OptionValuationPolicy, optionSide.OptionSettlementPolicy,
            optionSide.SettlementMeasure, optionSide.CongestionPayoffSign, acquisitionSide);
    }

    public override UnitPricingContract Declare(UnitValuationContext context) =>
        new(Id, RightKind == IsoFtrRightKind.Option ? OptionModelVersion : ModelVersion,
            DependenciesAt(context.Snapshot), UnitQuantity.Specification, Currency)
        {
            Time = ValuationTimeDependency.Pinned,
        };

    public override void ValidateValuationState(IBindingValuationState? state)
    {
        if (state is null) return;
        if (state is CashflowBindingValuation cash &&
            cash.Sides.Length == 1 &&
            cash.Sides[0].SideId == AcquisitionSide.Id)
        {
            cash.Require(AcquisitionSide);
            return;
        }
        throw new MarketDataException("settlement_scope",
            "An ISO transmission right admits only null or acquisition cashflow binding valuation state.");
    }

    public void ValidateTradeTerms(
        ExactDecimal mwQuantity,
        IsoFtrAcquisitionKind acquisitionKind,
        IsoFtrEntitlementSettlementBasis? entitlementSettlementBasis,
        Guid? pinnedEntitlementTradeId)
    {
        if (!Enum.IsDefined(acquisitionKind))
            throw new MarketDataException("iso_ftr_acquisition_kind", "Choose a supported FTR acquisition kind.");
        if (mwQuantity == default)
            throw new MarketDataException("iso_ftr_primary_quantity", "FTR trade MW quantity must be non-zero.");

        switch (acquisitionKind)
        {
            case IsoFtrAcquisitionKind.PrimaryAuction:
                if (mwQuantity.CompareTo(default) <= 0)
                    throw new MarketDataException("iso_ftr_primary_quantity",
                        RightKind == IsoFtrRightKind.Option
                            ? "Primary ISO auction options require strictly positive MW quantity; book a reverse option on (Sink -> Source) rather than a negative MW primary trade."
                            : "Primary ISO auction ownership requires strictly positive MW quantity; book counterflow on the reversed path (Sink -> Source).");
                if (AcquisitionSide.BillingSchedulePolicy == IsoFtrBillingSchedulePolicy.SecondaryBilateral)
                    throw new MarketDataException("iso_ftr_billing_schedule",
                        "Primary ISO auction trades cannot use secondary bilateral billing.");
                if (entitlementSettlementBasis is not null || pinnedEntitlementTradeId is not null)
                    throw new MarketDataException("iso_ftr_settlement_basis",
                        "Primary ISO auction trades do not carry a secondary entitlement settlement basis or pinned trade.");
                break;

            case IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost:
                if (RightKind == IsoFtrRightKind.Option)
                    throw new MarketDataException("iso_ftr_option_arr_unsupported",
                        "ARR self-schedule conversion creates a zero-cost FTR Obligation, not an FTR Option.");
                if (mwQuantity.CompareTo(default) <= 0)
                    throw new MarketDataException("iso_ftr_primary_quantity",
                        "ARR self-scheduled FTR ownership requires strictly positive MW quantity.");
                if (AcquisitionSide.BillingSchedulePolicy == IsoFtrBillingSchedulePolicy.SecondaryBilateral)
                    throw new MarketDataException("iso_ftr_billing_schedule",
                        "ARR self-scheduled FTR trades cannot use secondary bilateral billing.");
                if (AcquisitionSide.AcquisitionPrice.Value != default)
                    throw new MarketDataException("iso_ftr_arr_cost",
                        "ARR self-scheduled zero-cost FTRs require an explicit zero acquisition price.");
                if (entitlementSettlementBasis is not null || pinnedEntitlementTradeId is not null)
                    throw new MarketDataException("iso_ftr_settlement_basis",
                        "ARR self-scheduled FTRs do not carry a secondary entitlement settlement basis or pinned trade.");
                break;

            case IsoFtrAcquisitionKind.SecondaryTransfer:
                if (entitlementSettlementBasis is not { } basis || !Enum.IsDefined(basis))
                    throw new MarketDataException("iso_ftr_settlement_basis",
                        "Secondary bilateral FTR transfers require an explicit entitlement settlement basis.");
                if (basis == IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough)
                {
                    if (RightKind == IsoFtrRightKind.Option)
                        throw new MarketDataException("iso_ftr_settlement_basis",
                            "Secondary FTR option transfers support gross target allocation settlement only; ISO funded passthrough applies to obligations.");
                    if (pinnedEntitlementTradeId is null || pinnedEntitlementTradeId == Guid.Empty)
                        throw new MarketDataException("iso_ftr_passthrough_pin",
                            "ISO funded passthrough secondary transfers must pin the original primary FTR entitlement trade.");
                }
                else if (pinnedEntitlementTradeId is not null)
                {
                    throw new MarketDataException("iso_ftr_passthrough_pin",
                        "Gross target allocation secondary transfers must not pin a funded passthrough trade.");
                }
                break;
        }
    }

    public IsoFtrValuationBreakdown EvaluateConnectedBreakdown(
        ConnectedValuation valuation,
        ImmutableDictionary<CurveRequest, CurvePointKey> bindings,
        CurveBuild? authority,
        IBindingValuationState? bindingState,
        CancellationToken ct)
    {
        var env = valuation.Market(bindings, authority, ct);
        var dependencies = Sides.SelectMany(m => m.Side.DependenciesAt(valuation.Snapshot)).Distinct().ToImmutableArray();
        var discounting = new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted);
        var sideCtx = env.Context(discounting, dependencies, ct).WithBindingState(bindingState);
        return EvaluateBreakdown(sideCtx);
    }

    public IsoFtrValuationBreakdown EvaluateBreakdown(SideValuationContext context)
    {
        var valuation = PV(context);
        var target = ExactMoney.Zero(Currency);
        var acqCost = ExactMoney.Zero(Currency);
        var settled = 0;
        var totalHours = 0;
        var hoursCaptured = false;

        foreach (var member in valuation.Sides)
        {
            if (member.SideId == AcquisitionSide.Id)
            {
                acqCost = acqCost.Add(member.Value.PresentValue);
            }
            else
            {
                target = target.Add(member.Contribution);
                if (member.Value is IsoCongestionSideValuation cong)
                {
                    var sideTotal = cong.SettledHours + cong.UnsettledHours;
                    if (!hoursCaptured)
                    {
                        settled = cong.SettledHours;
                        totalHours = sideTotal;
                        hoursCaptured = true;
                    }
                    else
                    {
                        settled = Math.Min(settled, cong.SettledHours);
                        totalHours = Math.Max(totalHours, sideTotal);
                    }
                }
                else if (member.Value is IsoOptionSideValuation opt)
                {
                    settled = opt.SettledHours;
                    totalHours = opt.TotalHours;
                    hoursCaptured = true;
                }
            }
        }
        var unsettled = Math.Max(0, totalHours - settled);
        return new IsoFtrValuationBreakdown(target, acqCost, valuation.PresentValue, settled, unsettled, totalHours, valuation);
    }

    private static void RequireAcquisitionAlignment(
        ReferenceKey isoMarketKey,
        string isoMarketCode,
        ReferenceKey currency,
        ReferenceKey powerQuantity,
        DateOnly deliveryFrom,
        DateOnly deliveryTo,
        IsoFtrAcquisitionSide acquisitionSide)
    {
        if (acquisitionSide.IsoMarketKey != isoMarketKey ||
            acquisitionSide.IsoMarketCode != isoMarketCode ||
            acquisitionSide.Currency != currency ||
            acquisitionSide.PowerQuantity != powerQuantity ||
            acquisitionSide.DeliveryFrom != deliveryFrom ||
            acquisitionSide.DeliveryTo != deliveryTo)
            throw new MarketDataException("iso_ftr_composition",
                "Acquisition cost Side must match the congestion Side's exact ISO market, currency, MW quantity unit, and delivery window.");
    }
}
