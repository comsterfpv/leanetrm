using System.Collections.Immutable;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.MarketData.Iso.Ftr;

public enum IsoFtrValuationPolicy
{
    NodalCongestionCurve = 1,
    MarkToAuctionNodal = 2,
    PathSpreadCurve = 3,
}

public enum IsoFtrAcquisitionKind
{
    PrimaryAuction = 1,
    ArrSelfScheduleZeroCost = 2,
    SecondaryTransfer = 3,
}

public enum IsoFtrEntitlementSettlementBasis
{
    GrossTargetAllocation = 1,
    IsoFundedPassthrough = 2,
}

public enum IsoFtrBillingSchedulePolicy
{
    UpfrontAuctionInvoice = 1,
    ProRataMonthlyInstallment = 2,
    ProRataDailyInstallment = 3,
    SecondaryBilateral = 4,
}

public enum IsoFtrExcessAllocationKind
{
    MonthlyExcessAllocation = 1,
    AnnualSurplusTrueUp = 2,
    CrrBalancingAccountDistribution = 3,
}

public enum IsoFtrFundingAttributionPolicy
{
    ProRataPositiveTargets = 1,
}

public enum IsoFtrRightKind
{
    Obligation = 1,
    Option = 2,
}

public enum IsoFtrOptionSettlementPolicy
{
    StandardDaSpreadOption = 1,
    ErcotCrrOptionHubLz = 2,
    ErcotRnPtpOptionDerated = 3,
}

public enum IsoFtrOptionValuationPolicy
{
    BachelierHourlySpreadOption = 1,
    MarkToAuctionOption = 2,
    PathOptionMark = 3,
}

public static class IsoErcotSettlementPoints
{
    public static bool IsHubOrLoadZone(string? settlementPointType) =>
        settlementPointType is "HU" or "SH" or "AH" or "LZ" or "LZ_DC";

    public static bool IsResourceNode(string? settlementPointType) =>
        settlementPointType is "RN" or "PCCRN" or "LCCRN" or "PUN";
}

public static class IsoFtrWire
{
    public static IsoFtrRightKind ParseRightKind(string? value) => value switch
    {
        "obligation" => IsoFtrRightKind.Obligation,
        "option" => IsoFtrRightKind.Option,
        "option_with_refund" or "ercot_ptp_option_with_refund_v1" =>
            throw new MarketDataException("ercot_ptp_option_with_refund_unsupported",
                "ERCOT PTP Option with Refund is explicitly unsupported until a dedicated tariff-versioned policy is qualified."),
        _ => throw new MarketDataException("iso_ftr_right_kind",
            "Choose a supported FTR right kind (obligation or option).")
    };

    public static string Wire(IsoFtrRightKind value) => value switch
    {
        IsoFtrRightKind.Obligation => "obligation",
        IsoFtrRightKind.Option => "option",
        _ => throw new MarketDataException("iso_ftr_right_kind", "Unsupported FTR right kind.")
    };

    public static IsoFtrOptionSettlementPolicy ParseOptionSettlementPolicy(string? value) => value switch
    {
        "standard_da_spread_option_v1" => IsoFtrOptionSettlementPolicy.StandardDaSpreadOption,
        "ercot_crr_option_hub_lz_v1" => IsoFtrOptionSettlementPolicy.ErcotCrrOptionHubLz,
        "ercot_rn_ptp_option_derated_v1" => IsoFtrOptionSettlementPolicy.ErcotRnPtpOptionDerated,
        "ercot_ptp_option_with_refund_v1" or "option_with_refund" =>
            throw new MarketDataException("ercot_ptp_option_with_refund_unsupported",
                "ERCOT PTP Option with Refund is explicitly unsupported until a dedicated tariff-versioned policy is qualified."),
        _ => throw new MarketDataException("iso_ftr_option_settlement_policy",
            "Choose a supported FTR/CRR option settlement policy (standard DA spread option, ERCOT Hub/Load Zone option, or ERCOT Resource-Node derated option).")
    };

    public static string Wire(IsoFtrOptionSettlementPolicy value) => value switch
    {
        IsoFtrOptionSettlementPolicy.StandardDaSpreadOption => "standard_da_spread_option_v1",
        IsoFtrOptionSettlementPolicy.ErcotCrrOptionHubLz => "ercot_crr_option_hub_lz_v1",
        IsoFtrOptionSettlementPolicy.ErcotRnPtpOptionDerated => "ercot_rn_ptp_option_derated_v1",
        _ => throw new MarketDataException("iso_ftr_option_settlement_policy", "Unsupported FTR/CRR option settlement policy.")
    };

    public static IsoFtrOptionValuationPolicy ParseOptionValuationPolicy(string? value) => value switch
    {
        "bachelier_hourly_spread_option_v1" => IsoFtrOptionValuationPolicy.BachelierHourlySpreadOption,
        "mark_to_auction_option_v1" => IsoFtrOptionValuationPolicy.MarkToAuctionOption,
        "path_option_mark_v1" => IsoFtrOptionValuationPolicy.PathOptionMark,
        _ => throw new MarketDataException("iso_ftr_option_valuation_policy",
            "Choose a supported FTR/CRR option valuation policy (Bachelier hourly spread option, mark-to-auction option, or path option mark).")
    };

    public static string Wire(IsoFtrOptionValuationPolicy value) => value switch
    {
        IsoFtrOptionValuationPolicy.BachelierHourlySpreadOption => "bachelier_hourly_spread_option_v1",
        IsoFtrOptionValuationPolicy.MarkToAuctionOption => "mark_to_auction_option_v1",
        IsoFtrOptionValuationPolicy.PathOptionMark => "path_option_mark_v1",
        _ => throw new MarketDataException("iso_ftr_option_valuation_policy", "Unsupported FTR/CRR option valuation policy.")
    };

    public static IsoFtrVolatilityInputMode ParseVolatilityInputMode(string? value) => value switch
    {
        "path_normal_spread_vol_v1" => IsoFtrVolatilityInputMode.PathNormalSpreadVol,
        "nodal_normal_vol_with_correlation_v1" => IsoFtrVolatilityInputMode.NodalNormalVolWithCorrelation,
        _ => throw new MarketDataException("iso_ftr_option_vol_mode",
            "Choose an explicit Bachelier volatility input mode (path normal spread volatility or nodal normal volatilities with correlation).")
    };

    public static string Wire(IsoFtrVolatilityInputMode value) => value switch
    {
        IsoFtrVolatilityInputMode.PathNormalSpreadVol => "path_normal_spread_vol_v1",
        IsoFtrVolatilityInputMode.NodalNormalVolWithCorrelation => "nodal_normal_vol_with_correlation_v1",
        _ => throw new MarketDataException("iso_ftr_option_vol_mode", "Unsupported Bachelier volatility input mode.")
    };

    public static IsoFtrValuationPolicy ParseValuationPolicy(string? value) => value switch
    {
        "nodal_congestion_curve_v1" => IsoFtrValuationPolicy.NodalCongestionCurve,
        "mark_to_auction_nodal_v1" => IsoFtrValuationPolicy.MarkToAuctionNodal,
        "path_spread_curve_v1" => IsoFtrValuationPolicy.PathSpreadCurve,
        _ => throw new MarketDataException("iso_ftr_valuation_policy",
            "Choose a supported FTR valuation policy (nodal congestion curve, mark-to-auction nodal, or path spread curve).")
    };

    public static string Wire(IsoFtrValuationPolicy value) => value switch
    {
        IsoFtrValuationPolicy.NodalCongestionCurve => "nodal_congestion_curve_v1",
        IsoFtrValuationPolicy.MarkToAuctionNodal => "mark_to_auction_nodal_v1",
        IsoFtrValuationPolicy.PathSpreadCurve => "path_spread_curve_v1",
        _ => throw new MarketDataException("iso_ftr_valuation_policy", "Unsupported FTR valuation policy.")
    };

    public static IsoFtrAcquisitionKind ParseAcquisitionKind(string? value) => value switch
    {
        "primary_auction" => IsoFtrAcquisitionKind.PrimaryAuction,
        "arr_self_schedule_zero_cost" => IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost,
        "secondary_transfer" => IsoFtrAcquisitionKind.SecondaryTransfer,
        _ => throw new MarketDataException("iso_ftr_acquisition_kind",
            "Choose a supported FTR acquisition kind (primary auction, ARR self-schedule, or secondary transfer).")
    };

    public static string Wire(IsoFtrAcquisitionKind value) => value switch
    {
        IsoFtrAcquisitionKind.PrimaryAuction => "primary_auction",
        IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost => "arr_self_schedule_zero_cost",
        IsoFtrAcquisitionKind.SecondaryTransfer => "secondary_transfer",
        _ => throw new MarketDataException("iso_ftr_acquisition_kind", "Unsupported FTR acquisition kind.")
    };

    public static IsoFtrEntitlementSettlementBasis ParseSettlementBasis(string? value) => value switch
    {
        "gross_target_allocation_v1" => IsoFtrEntitlementSettlementBasis.GrossTargetAllocation,
        "iso_funded_passthrough_v1" => IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough,
        _ => throw new MarketDataException("iso_ftr_settlement_basis",
            "Choose an explicit secondary entitlement settlement basis (gross target allocation or ISO funded passthrough).")
    };

    public static string Wire(IsoFtrEntitlementSettlementBasis value) => value switch
    {
        IsoFtrEntitlementSettlementBasis.GrossTargetAllocation => "gross_target_allocation_v1",
        IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough => "iso_funded_passthrough_v1",
        _ => throw new MarketDataException("iso_ftr_settlement_basis", "Unsupported secondary entitlement settlement basis.")
    };

    public static IsoFtrBillingSchedulePolicy ParseBillingSchedulePolicy(string? value) => value switch
    {
        "upfront_auction_invoice_v1" => IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice,
        "pro_rata_monthly_installment_v1" => IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment,
        "pro_rata_daily_installment_v1" => IsoFtrBillingSchedulePolicy.ProRataDailyInstallment,
        "secondary_bilateral_v1" => IsoFtrBillingSchedulePolicy.SecondaryBilateral,
        _ => throw new MarketDataException("iso_ftr_billing_schedule",
            "Choose a supported ISO FTR billing schedule policy.")
    };

    public static string Wire(IsoFtrBillingSchedulePolicy value) => value switch
    {
        IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice => "upfront_auction_invoice_v1",
        IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment => "pro_rata_monthly_installment_v1",
        IsoFtrBillingSchedulePolicy.ProRataDailyInstallment => "pro_rata_daily_installment_v1",
        IsoFtrBillingSchedulePolicy.SecondaryBilateral => "secondary_bilateral_v1",
        _ => throw new MarketDataException("iso_ftr_billing_schedule", "Unsupported ISO FTR billing schedule policy.")
    };

    public static IsoFtrExcessAllocationKind ParseExcessAllocationKind(string? value) => value switch
    {
        "monthly_excess_allocation" => IsoFtrExcessAllocationKind.MonthlyExcessAllocation,
        "annual_surplus_true_up" => IsoFtrExcessAllocationKind.AnnualSurplusTrueUp,
        "crr_balancing_account_distribution" => IsoFtrExcessAllocationKind.CrrBalancingAccountDistribution,
        _ => throw new MarketDataException("iso_ftr_excess_allocation",
            "Choose a supported ISO period excess allocation kind.")
    };

    public static string Wire(IsoFtrExcessAllocationKind value) => value switch
    {
        IsoFtrExcessAllocationKind.MonthlyExcessAllocation => "monthly_excess_allocation",
        IsoFtrExcessAllocationKind.AnnualSurplusTrueUp => "annual_surplus_true_up",
        IsoFtrExcessAllocationKind.CrrBalancingAccountDistribution => "crr_balancing_account_distribution",
        _ => throw new MarketDataException("iso_ftr_excess_allocation", "Unsupported ISO period excess allocation kind.")
    };

    public static IsoFtrFundingAttributionPolicy ParseAttributionPolicy(string? value) => value switch
    {
        "pro_rata_positive_targets_v1" => IsoFtrFundingAttributionPolicy.ProRataPositiveTargets,
        _ => throw new MarketDataException("iso_ftr_funding_attribution",
            "Choose a supported ISO FTR shortfall attribution policy.")
    };

    public static string Wire(IsoFtrFundingAttributionPolicy value) => value switch
    {
        IsoFtrFundingAttributionPolicy.ProRataPositiveTargets => "pro_rata_positive_targets_v1",
        _ => throw new MarketDataException("iso_ftr_funding_attribution", "Unsupported ISO FTR shortfall attribution policy.")
    };
}

[EconomicDefinition("iso_ftr_actual_rule_v1")]
public sealed record IsoFtrActualRuleTerm
{
    public static readonly IsoFtrActualRuleTerm IntervalEndDue = new("interval_end", 0, IntervalActualRule.SupportedVersion);
    public static readonly IsoFtrActualRuleTerm PjmDayAheadReplay = new("interval_end", 0, IntervalActualRule.PjmDayAheadReplay);

    [IdentityField] public string Anchor { get; }
    [IdentityField] public int OffsetMinutes { get; }
    [IdentityField] public string Version { get; }

    public IsoFtrActualRuleTerm(string anchor, int offsetMinutes, string version)
    {
        if (anchor is not ("interval_start" or "interval_end") || offsetMinutes is < 0 or > 10080 ||
            version is not (IntervalActualRule.SupportedVersion or IntervalActualRule.PjmDayAheadReplay))
            throw new MarketDataException("iso_ftr_actual_rule", "Supply a supported explicit ISO interval actual rule.");
        if (version == IntervalActualRule.PjmDayAheadReplay && (anchor != "interval_end" || offsetMinutes != 0))
            throw new MarketDataException("iso_ftr_actual_rule", "PJM day-ahead normal release replay requires interval_end with zero offset.");
        Anchor = anchor;
        OffsetMinutes = offsetMinutes;
        Version = version;
    }

    public IntervalActualRule ToIntervalActualRule(PowerClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (Version == IntervalActualRule.PjmDayAheadReplay)
        {
            if (clock.Id != "America/New_York")
                throw new MarketDataException("iso_ftr_actual_rule", "PJM day-ahead normal release replay requires the America/New_York market clock.");
            return new IntervalActualRule(Anchor, OffsetMinutes, Version) { ReleaseClock = clock };
        }
        return new IntervalActualRule(Anchor, OffsetMinutes, Version);
    }
}

[EconomicDefinition("iso_ftr_tou_grid_v1")]
public sealed record IsoFtrTouGridTerm
{
    [IdentityField] public string ClockFingerprint { get; }
    [IdentityField] public int IntervalMinutes { get; }
    [IdentityField] public string NonHolidaysMask { get; }
    [IdentityField] public string HolidaysMask { get; }
    [IdentityField] public ImmutableArray<DateOnly> Holidays { get; }

    public IsoFtrTouGridTerm(
        string clockFingerprint,
        int intervalMinutes,
        string nonHolidaysMask,
        string holidaysMask,
        ImmutableArray<DateOnly> holidays)
    {
        if (string.IsNullOrWhiteSpace(clockFingerprint) || intervalMinutes != 60)
            throw new MarketDataException("iso_ftr_tou_grid", "ISO FTR time-of-use grids require a pinned 60-minute market clock fingerprint.");
        _ = new TimeOfUse(intervalMinutes, nonHolidaysMask, holidaysMask);
        if (holidays.IsDefault || holidays.Distinct().Count() != holidays.Length)
            throw new MarketDataException("iso_ftr_tou_grid", "Supply distinct explicit holiday dates.");
        ClockFingerprint = clockFingerprint;
        IntervalMinutes = intervalMinutes;
        NonHolidaysMask = nonHolidaysMask;
        HolidaysMask = holidaysMask;
        Holidays = [..holidays.OrderBy(d => d)];
    }

    public static IsoFtrTouGridTerm From(PowerClock clock, TimeOfUse mask, IReadOnlyList<DateOnly> holidays)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(mask);
        ArgumentNullException.ThrowIfNull(holidays);
        return new IsoFtrTouGridTerm(clock.Fingerprint, mask.Minutes, mask.NonHolidays, mask.Holidays, [..holidays.Distinct().OrderBy(d => d)]);
    }

    public TimeOfUse ToTimeOfUse() => new(IntervalMinutes, NonHolidaysMask, HolidaysMask);

    public ImmutableArray<PowerInterval> CompileHours(DateOnly from, DateOnly to, PowerClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (clock.Fingerprint != ClockFingerprint)
            throw new MarketDataException("iso_ftr_clock", "Supplied market clock does not match the contract's pinned clock fingerprint.");
        if (to <= from)
            throw new MarketDataException("iso_ftr_period", "Delivery period end date must follow start date.");

        var mask = ToTimeOfUse();
        var builder = ImmutableArray.CreateBuilder<PowerInterval>();
        var cursor = from;
        while (cursor < to)
        {
            var chunkEnd = cursor.AddDays(365) < to ? cursor.AddDays(365) : to;
            var chunkHolidays = Holidays.IsEmpty
                ? Array.Empty<DateOnly>()
                : Holidays.Where(d => d >= cursor && d < chunkEnd).ToArray();
            builder.AddRange(PowerHours.Compile(cursor, chunkEnd, clock, mask, chunkHolidays, IntervalMinutes));
            cursor = chunkEnd;
        }
        return builder.ToImmutable();
    }

    public bool Equals(IsoFtrTouGridTerm? other) =>
        other is not null &&
        ClockFingerprint == other.ClockFingerprint &&
        IntervalMinutes == other.IntervalMinutes &&
        NonHolidaysMask == other.NonHolidaysMask &&
        HolidaysMask == other.HolidaysMask &&
        Holidays.SequenceEqual(other.Holidays);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ClockFingerprint, StringComparer.Ordinal);
        hash.Add(IntervalMinutes);
        hash.Add(NonHolidaysMask, StringComparer.Ordinal);
        hash.Add(HolidaysMask, StringComparer.Ordinal);
        foreach (var d in Holidays) hash.Add(d);
        return hash.ToHashCode();
    }
}

[EconomicDefinition("iso_ftr_period_term_v1")]
public sealed record IsoFtrPeriodTerm
{
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public DateTimeOffset PaymentAt { get; }
    [IdentityField] public CurveRequest? ForwardCurve { get; }

    public IsoFtrPeriodTerm(DateOnly deliveryFrom, DateOnly deliveryTo, DateTimeOffset paymentAt, CurveRequest? forwardCurve)
    {
        if (deliveryTo <= deliveryFrom || deliveryFrom.Year < 2000 || deliveryTo.Year > 2100)
            throw new MarketDataException("iso_ftr_period", "FTR settlement periods must be ordered within 2000–2100.");
        if (!TradingInstant.IsSupported(paymentAt))
            throw new MarketDataException("iso_ftr_period", "Supply an explicit supported UTC payment date.");
        DeliveryFrom = deliveryFrom;
        DeliveryTo = deliveryTo;
        PaymentAt = paymentAt;
        ForwardCurve = forwardCurve;
    }
}

[EconomicDefinition("iso_ftr_acquisition_installment_v1")]
public sealed record IsoFtrAcquisitionInstallment
{
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public DateTimeOffset PaymentAt { get; }
    [IdentityField] public ExactRatio Allocation { get; }

    public IsoFtrAcquisitionInstallment(DateOnly deliveryFrom, DateOnly deliveryTo, DateTimeOffset paymentAt, ExactRatio allocation)
    {
        if (deliveryTo <= deliveryFrom || deliveryFrom.Year < 2000 || deliveryTo.Year > 2100)
            throw new MarketDataException("iso_ftr_acquisition", "Acquisition installment windows must be ordered within 2000–2100.");
        if (!TradingInstant.IsSupported(paymentAt))
            throw new MarketDataException("iso_ftr_acquisition", "Supply an explicit supported UTC installment payment date.");
        if (allocation is null || allocation.Numerator <= 0 || allocation.Denominator <= 0)
            throw new MarketDataException("iso_ftr_acquisition", "Each acquisition installment requires a strictly positive rational allocation.");
        DeliveryFrom = deliveryFrom;
        DeliveryTo = deliveryTo;
        PaymentAt = paymentAt;
        Allocation = allocation;
    }
}

[EconomicDefinition("iso_ftr_interval_actual_v1")]
public sealed record IsoFtrIntervalActualBinding
{
    [IdentityField] public DateTimeOffset Start { get; }
    [IdentityField] public DateTimeOffset End { get; }
    [IdentityField] public UnitPrice Price { get; }
    [IdentityField] public DateTimeOffset KnownAt { get; }
    [IdentityField] public Guid BatchId { get; }
    [IdentityField] public int? Revision { get; }

    public IsoFtrIntervalActualBinding(DateTimeOffset start, DateTimeOffset end, UnitPrice price, DateTimeOffset knownAt, Guid batchId, int? revision)
    {
        if (!TradingInstant.IsSupported(start) || !TradingInstant.IsSupported(end) || end <= start || !TradingInstant.IsSupported(knownAt))
            throw new MarketDataException("iso_ftr_actual", "Supply exact ordered UTC boundaries and knowledge instant for captured actuals.");
        if (price is null || batchId == Guid.Empty || (revision is not null && revision < 1))
            throw new MarketDataException("iso_ftr_actual", "Supply exact price, batch identity, and positive revision for captured actuals.");
        Start = start;
        End = end;
        Price = price;
        KnownAt = knownAt;
        BatchId = batchId;
        Revision = revision;
    }

    public IntervalActual ToIntervalActual() => new(Start, End, Price, KnownAt, BatchId, Revision);
}

[EconomicDefinition("iso_ftr_nodal_mta_mark_v1")]
public sealed record IsoFtrNodalMtaMark
{
    [IdentityField] public Guid AuctionId { get; }
    [IdentityField] public Guid MarkId { get; }
    [IdentityField] public Guid NodeId { get; }
    [IdentityField] public string TouClassCode { get; }
    [IdentityField] public IsoPriceUnitBasis PriceUnitBasis { get; }
    [IdentityField] public ExactDecimal RawClearingPrice { get; }
    [IdentityField] public ExactUnitPrice NormalizedHourlyRate { get; }
    [IdentityField] public string DocumentSha256 { get; }

    private IsoFtrNodalMtaMark(
        Guid auctionId,
        Guid markId,
        Guid nodeId,
        string touClassCode,
        IsoPriceUnitBasis priceUnitBasis,
        ExactDecimal rawClearingPrice,
        ExactUnitPrice normalizedHourlyRate,
        string documentSha256)
    {
        AuctionId = auctionId;
        MarkId = markId;
        NodeId = nodeId;
        TouClassCode = touClassCode;
        PriceUnitBasis = priceUnitBasis;
        RawClearingPrice = rawClearingPrice;
        NormalizedHourlyRate = normalizedHourlyRate;
        DocumentSha256 = documentSha256;
    }

    public static IsoFtrNodalMtaMark Create(
        IsoMarketContract market,
        IsoAuctionClearingPrice mark,
        IsoAuctionDefinition auction,
        PowerClock clock,
        TimeOfUse touMask,
        DateOnly[] holidays,
        PriceUnit energyPriceUnit)
    {
        ArgumentNullException.ThrowIfNull(mark);
        if (mark.RightType != IsoRightType.Obligation || mark.NodeId is null)
            throw new MarketDataException("iso_ftr_mta_mark", "Nodal MTA valuation requires an obligation nodal clearing price.");
        var normalized = IsoAuctionMarkNormalizer.NormalizeToHourlyRate(market, mark, auction, clock, touMask, holidays, energyPriceUnit);
        return new IsoFtrNodalMtaMark(
            auction.Id, mark.Id, mark.NodeId.Value, mark.TouClassCode,
            mark.PriceUnitBasis, mark.ClearingPrice, normalized, mark.DocumentSha256);
    }
}

[EconomicDefinition("iso_ftr_period_mta_mark_v1")]
public sealed record IsoFtrPeriodMtaMark(
    [property: IdentityField] DateOnly DeliveryFrom,
    [property: IdentityField] DateOnly DeliveryTo,
    [property: IdentityField] IsoFtrNodalMtaMark Mark);

[EconomicDefinition("iso_ftr_node_market_binding_v1")]
public sealed record IsoFtrNodeMarketBinding
{
    [IdentityField] public ImmutableArray<IsoFtrIntervalActualBinding> Actuals { get; }
    [IdentityField] public ImmutableArray<IsoFtrPeriodMtaMark> MtaMarks { get; }

    public IsoFtrNodeMarketBinding(
        ImmutableArray<IsoFtrIntervalActualBinding> actuals,
        ImmutableArray<IsoFtrPeriodMtaMark> mtaMarks)
    {
        if (actuals.IsDefault || mtaMarks.IsDefault || actuals.Any(a => a is null) || mtaMarks.Any(m => m is null || m.Mark is null))
            throw new MarketDataException("iso_ftr_market_binding", "Supply explicit non-null actual and MTA binding collections.");
        Actuals = [..actuals.OrderBy(a => a.Start)];
        MtaMarks = [..mtaMarks.OrderBy(m => m.DeliveryFrom).ThenBy(m => m.DeliveryTo)];
    }

    public bool Equals(IsoFtrNodeMarketBinding? other) =>
        other is not null && Actuals.SequenceEqual(other.Actuals) && MtaMarks.SequenceEqual(other.MtaMarks);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var a in Actuals) hash.Add(a);
        foreach (var m in MtaMarks) hash.Add(m);
        return hash.ToHashCode();
    }
}

[EconomicDefinition("iso_ftr_path_market_binding_v1")]
public sealed record IsoFtrPathMarketBinding
{
    [IdentityField] public ImmutableArray<IsoFtrIntervalActualBinding> SourceActuals { get; }
    [IdentityField] public ImmutableArray<IsoFtrIntervalActualBinding> SinkActuals { get; }

    public IsoFtrPathMarketBinding(
        ImmutableArray<IsoFtrIntervalActualBinding> sourceActuals,
        ImmutableArray<IsoFtrIntervalActualBinding> sinkActuals)
    {
        if (sourceActuals.IsDefault || sinkActuals.IsDefault || sourceActuals.Any(a => a is null) || sinkActuals.Any(a => a is null))
            throw new MarketDataException("iso_ftr_market_binding", "Supply explicit non-null source and sink actual collections.");
        SourceActuals = [..sourceActuals.OrderBy(a => a.Start)];
        SinkActuals = [..sinkActuals.OrderBy(a => a.Start)];
    }

    public bool Equals(IsoFtrPathMarketBinding? other) =>
        other is not null && SourceActuals.SequenceEqual(other.SourceActuals) && SinkActuals.SequenceEqual(other.SinkActuals);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var a in SourceActuals) hash.Add(a);
        foreach (var a in SinkActuals) hash.Add(a);
        return hash.ToHashCode();
    }
}
