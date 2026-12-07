using System.Collections.Immutable;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Iso;
using OpenEtrm.MarketData.Iso.Ftr;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

internal static class IsoFtrObligationChecks
{
    private static readonly Guid CatalogId = Guid.Parse("71000000-0000-0000-0000-000000000001");
    private static readonly Guid RefRevisionId = Guid.Parse("71000000-0000-0000-0000-000000000002");
    private static readonly Guid DefRevisionId = Guid.Parse("71000000-0000-0000-0000-000000000003");
    private static readonly ReferenceRevision RefRev = new(CatalogId, RefRevisionId);
    private static readonly DefinitionRevision DefRev = new(CatalogId, DefRevisionId);

    private static readonly ReferenceKey Usd = new(RefRev, "usd");
    private static readonly ReferenceKey Mwh = new(RefRev, "mwh");
    private static readonly ReferenceKey Mw = new(RefRev, "mw");
    private static readonly ReferenceKey PjmMarketKey = new(RefRev, "pjm");
    private static readonly ReferenceKey ErcotMarketKey = new(RefRev, "ercot");
    private static readonly ReferenceKey NyisoMarketKey = new(RefRev, "nyiso");
    private static readonly ReferenceKey PjmClockKey = new(RefRev, "ept");
    private static readonly ReferenceKey ErcotClockKey = new(RefRev, "cpt");
    private static readonly ReferenceKey NercCalKey = new(RefRev, "nerc");

    private static readonly PriceUnit UsdPerMwh = new(Usd, Mwh, ExactDecimal.Parse("1"));
    private static readonly PriceUnit UsdPerMw = new(Usd, Mw, ExactDecimal.Parse("1"));
    private static readonly Quantity OneMw = new(ExactDecimal.Parse("1"), Mw);

    private static readonly PowerClock EptClock = PowerClock.Capture(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
    private static readonly PowerClock CptClock = PowerClock.Capture(TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"));
    private static readonly SideCalendarPolicy NeutralCalendars = new(
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        SideCalendarPolicy.Implementation);

    private static readonly Guid NodeA = Guid.Parse("72000000-0000-0000-0000-000000000001");
    private static readonly Guid NodeB = Guid.Parse("72000000-0000-0000-0000-000000000002");
    private static readonly Guid NodeC = Guid.Parse("72000000-0000-0000-0000-000000000003");
    private static readonly Guid NodeD = Guid.Parse("72000000-0000-0000-0000-000000000004");
    private static readonly Guid Account1 = Guid.Parse("73000000-0000-0000-0000-000000000001");
    private static readonly Guid Book1 = Guid.Parse("74000000-0000-0000-0000-000000000001");
    private static readonly Guid Book2 = Guid.Parse("74000000-0000-0000-0000-000000000002");

    private static readonly string ShaA = new('a', 64);

    internal static void Run()
    {
        CheckParticipantHourFundingAndExcessAllocations();
        CheckReversedPathVsSoldEntitlement();
        CheckMarkToAuctionUnitBasisOracles();
        CheckPjmDstProRataAndDayAheadReplay();
        CheckErcotUpfrontPaidInvoiceAndPeakPartitions();
        CheckNyisoInvertedSignValuationAndRisk();
        CheckPathSpreadZeroNodalDependency();
        CheckCrossBookAndCrossPathD516Reuse();
        CheckHardeningInvariants();
        Console.WriteLine("PASS ISO FTR obligations: participant-hour funding, reversed-path vs sold-entitlement, MTA bases, PJM DST/DA replay, ERCOT upfront paid state, NYISO -1 risk, path-spread isolation, D516 reuse, and hardening invariants verified");
    }

    internal static void InspectSchedules(Action<SidedInstrument, SideValuationContext> inspect)
    {
        var pjm = PjmContract();
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 8, 1);
        var paymentAt = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var tou = IsoMarketContract.BuildTouMask("on_peak", 60, 7, 23, false);
        DateOnly[] holidays = [new(2026, 7, 3)];
        var grid = IsoFtrTouGridTerm.From(EptClock, tou, holidays);
        var srcCurve = MakeCurveRequest("pjm_cong_a", from, to, Guid.Parse("75000000-0000-0000-0000-000000000001"));
        var sinkCurve = MakeCurveRequest("pjm_cong_b", from, to, Guid.Parse("75000000-0000-0000-0000-000000000002"));
        var pathCurve = MakeCurveRequest("pjm_path_ab", from, to, Guid.Parse("75000000-0000-0000-0000-000000000003"));

        var srcSide = new IsoNodeCongestionSide(
            Guid.Parse("76000000-0000-0000-0000-000000000001"),
            pjm, NodeA, "on_peak", grid, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve,
            IsoFtrActualRuleTerm.PjmDayAheadReplay,
            [new(from, to, paymentAt, srcCurve)], NeutralCalendars);
        var sinkSide = new IsoNodeCongestionSide(
            Guid.Parse("76000000-0000-0000-0000-000000000002"),
            pjm, NodeB, "on_peak", grid, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve,
            IsoFtrActualRuleTerm.PjmDayAheadReplay,
            [new(from, to, paymentAt, sinkCurve)], NeutralCalendars);
        var acqSide = new IsoFtrAcquisitionSide(
            Guid.Parse("76000000-0000-0000-0000-000000000003"),
            pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment, IsoPriceUnitBasis.PerMwPeriod,
            new UnitPrice(ExactDecimal.Parse("1760"), UsdPerMw),
            [new(from, to, paymentAt, ExactRatio.One)], NeutralCalendars);

        var nodalInstrument = IsoTransmissionRightInstrument.CreateNodal(
            Guid.Parse("77000000-0000-0000-0000-000000000001"),
            sinkSide, srcSide, acqSide);

        var pathSide = new IsoPathCongestionSide(
            Guid.Parse("76000000-0000-0000-0000-000000000004"),
            pjm, NodeA, NodeB, "on_peak", grid, EptClock,
            IsoFtrActualRuleTerm.PjmDayAheadReplay,
            [new(from, to, paymentAt, pathCurve)], NeutralCalendars);
        var pathInstrument = IsoTransmissionRightInstrument.CreatePathSpread(
            Guid.Parse("77000000-0000-0000-0000-000000000002"),
            pathSide, acqSide);

        var valuationAt = new DateTimeOffset(2026, 6, 15, 16, 0, 0, TimeSpan.Zero);
        var (build, _) = BuildCurveMarket(valuationAt, [
            (srcCurve, from, to, ExactDecimal.Parse("4")),
            (sinkCurve, from, to, ExactDecimal.Parse("12")),
            (pathCurve, from, to, ExactDecimal.Parse("8")),
        ]);
        var ctx = new SideValuationContext(build, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        inspect(nodalInstrument, ctx);
        inspect(pathInstrument, ctx);
    }

    private static void CheckParticipantHourFundingAndExcessAllocations()
    {
        var h1Start = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        var h1End = h1Start.AddHours(1);
        var h2Start = h1End;
        var h2End = h2Start.AddHours(1);
        var ratio85 = new ExactRatio(85, 100);

        // Oracle 1: Offsetting paths in the same hour (+100 and -80 at 85% -> net +20 -> funded 17, shortfall -3; NOT 85 - 80 = 5)
        var t1 = Guid.Parse("78000000-0000-0000-0000-000000000001");
        var t2 = Guid.Parse("78000000-0000-0000-0000-000000000002");
        var b1 = Guid.Parse("78000000-0000-0000-0000-000000000101");
        var b2 = Guid.Parse("78000000-0000-0000-0000-000000000102");
        var offsetting = IsoFtrAccountHourSettlement.Calculate(
            Account1, "pjm", h1Start, h1End, Usd, ratio85,
            [
                new(t1, b1, NodeA, NodeB, ExactDecimal.Parse("10"), ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("10"), UsdPerMwh))),
                new(t2, b2, NodeB, NodeC, ExactDecimal.Parse("8"), ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("-10"), UsdPerMwh))),
            ]);
        AssertEqual(ExactMoney.Parse("100", Usd), offsetting.GrossPositiveTargets, "offsetting gross positive");
        AssertEqual(ExactMoney.Parse("-80", Usd), offsetting.GrossNegativeTargets, "offsetting gross negative");
        AssertEqual(ExactMoney.Parse("20", Usd), offsetting.NetTarget, "offsetting net target");
        AssertEqual(ExactMoney.Parse("17", Usd), offsetting.FundedAmount, "offsetting funded = 0.85 * 20 = 17");
        AssertEqual(ExactMoney.Parse("-3", Usd), offsetting.FundingShortfall, "offsetting shortfall = -3");

        // Optional trade shortfall attribution preserves exact conservation
        var attributed = IsoFtrFundingAttribution.AttributeShortfall(offsetting, IsoFtrFundingAttributionPolicy.ProRataPositiveTargets);
        AssertEqual(ExactMoney.Parse("-3", Usd), attributed.Single(a => a.TradeId == t1).AttributedShortfall, "positive trade carries shortfall");
        AssertEqual(ExactMoney.Parse("0", Usd), attributed.Single(a => a.TradeId == t2).AttributedShortfall, "counterflow trade carries zero shortfall");

        // Oracle 2: Alternating-sign hours in the same month (+100 in hour 1, -80 in hour 2 at 85% -> 85 + (-80) = 5; NOT 0.85 * 20 = 17)
        var hour1 = IsoFtrAccountHourSettlement.Calculate(
            Account1, "pjm", h1Start, h1End, Usd, ratio85,
            [new(t1, b1, NodeA, NodeB, ExactDecimal.Parse("10"), ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("10"), UsdPerMwh)))]);
        var hour2 = IsoFtrAccountHourSettlement.Calculate(
            Account1, "pjm", h2Start, h2End, Usd, ratio85,
            [new(t1, b1, NodeA, NodeB, ExactDecimal.Parse("8"), ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("-10"), UsdPerMwh)))]);

        AssertEqual(ExactMoney.Parse("85", Usd), hour1.FundedAmount, "hour 1 funded = 85");
        AssertEqual(ExactMoney.Parse("-15", Usd), hour1.FundingShortfall, "hour 1 shortfall = -15");
        AssertEqual(ExactMoney.Parse("-80", Usd), hour2.FundedAmount, "hour 2 net negative billed 100% = -80");
        AssertEqual(ExactMoney.Parse("0", Usd), hour2.FundingShortfall, "hour 2 shortfall = 0");

        // Separate monthly excess congestion + annual surplus true-up do not mutate hourly targets or shortfalls
        var excess = new IsoFtrPeriodExcessAllocation(
            Guid.Parse("79000000-0000-0000-0000-000000000001"), Account1, "pjm",
            new DateOnly(2026, 7, 1), new DateOnly(2026, 8, 1),
            IsoFtrExcessAllocationKind.MonthlyExcessAllocation,
            ExactMoney.Parse("9", Usd), 1, "OperatorRetainedFile", ShaA);
        var trueUp = new IsoFtrPeriodExcessAllocation(
            Guid.Parse("79000000-0000-0000-0000-000000000002"), Account1, "pjm",
            new DateOnly(2026, 6, 1), new DateOnly(2027, 6, 1),
            IsoFtrExcessAllocationKind.AnnualSurplusTrueUp,
            ExactMoney.Parse("4", Usd), 1, "OperatorRetainedFile", ShaA);

        var summary = IsoFtrPeriodFundingSummary.Summarize(Account1, "pjm", Usd, [hour1, hour2], [excess, trueUp]);
        AssertEqual(ExactMoney.Parse("20", Usd), summary.TotalNetTargets, "period net targets = 100 - 80 = 20");
        AssertEqual(ExactMoney.Parse("-15", Usd), summary.TotalHourlyShortfalls, "period hourly shortfalls unchanged = -15");
        AssertEqual(ExactMoney.Parse("5", Usd), summary.TotalHourlyFunded, "period hourly funded = 85 - 80 = 5 (NOT 17)");
        AssertEqual(ExactMoney.Parse("13", Usd), summary.TotalPeriodExcessAllocations, "period excess + true-up = 9 + 4 = 13");
        AssertEqual(ExactMoney.Parse("18", Usd), summary.NetPeriodFundedCash, "net cash = 5 + 13 = 18");

        // Refuse funding ratio > 1
        ExpectError("iso_ftr_funding_ratio", () => IsoFtrAccountHourSettlement.Calculate(
            Account1, "pjm", h1Start, h1End, Usd, new ExactRatio(101, 100),
            [new(t1, b1, NodeA, NodeB, ExactDecimal.Parse("1"), ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("10"), UsdPerMwh)))]));
    }

    private static void CheckReversedPathVsSoldEntitlement()
    {
        var hStart = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        var hEnd = hStart.AddHours(1);
        var ratio85 = new ExactRatio(85, 100);
        var spreadAB = ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("100"), UsdPerMwh));
        var spreadBA = ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("-100"), UsdPerMwh));

        var primaryABTrade = Guid.Parse("78100000-0000-0000-0000-000000000001");
        var primaryBATrade = Guid.Parse("78100000-0000-0000-0000-000000000002");

        // 1. Primary +1 MW on (A -> B): +100 target, +85 funded when un-offset at 85%
        var primaryAB = IsoFtrAccountHourSettlement.Calculate(
            Account1, "pjm", hStart, hEnd, Usd, ratio85,
            [new(primaryABTrade, Guid.NewGuid(), NodeA, NodeB, ExactDecimal.Parse("1"), spreadAB)]);
        AssertEqual(ExactMoney.Parse("100", Usd), primaryAB.NetTarget, "primary A->B target = +100");
        AssertEqual(ExactMoney.Parse("85", Usd), primaryAB.FundedAmount, "primary A->B funded = +85");

        // 2. Primary +1 MW on reversed path (B -> A): -100 target, -100 billed in full
        var primaryBA = IsoFtrAccountHourSettlement.Calculate(
            Account1, "pjm", hStart, hEnd, Usd, ratio85,
            [new(primaryBATrade, Guid.NewGuid(), NodeB, NodeA, ExactDecimal.Parse("1"), spreadBA)]);
        AssertEqual(ExactMoney.Parse("-100", Usd), primaryBA.NetTarget, "primary B->A target = -100");
        AssertEqual(ExactMoney.Parse("-100", Usd), primaryBA.FundedAmount, "primary B->A billed 100% = -100");

        // 3. Secondary -1 MW on (A -> B) under gross_target_allocation_v1: -100 (exact linear scaling)
        var secGross = IsoFtrSecondaryEntitlementSettlement.CalculateHour(
            ExactDecimal.Parse("-1"),
            IsoFtrEntitlementSettlementBasis.GrossTargetAllocation,
            spreadAB,
            pinnedEntitlementFundedPerMw: null);
        AssertEqual(ExactMoney.Parse("-100", Usd), secGross, "secondary gross -1 MW on A->B = -100");

        // 4. Secondary -1 MW on (A -> B) under iso_funded_passthrough_v1: -85 (distinct from reversed B->A's -100!)
        var pinnedUnitFunded = ExactUnitPrice.FromFraction(
            System.Numerics.BigInteger.Parse(primaryAB.FundedAmount.Numerator, System.Globalization.CultureInfo.InvariantCulture),
            System.Numerics.BigInteger.Parse(primaryAB.FundedAmount.Denominator, System.Globalization.CultureInfo.InvariantCulture),
            UsdPerMwh);
        var secPassthrough = IsoFtrSecondaryEntitlementSettlement.CalculateHour(
            ExactDecimal.Parse("-1"),
            IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough,
            spreadAB,
            pinnedEntitlementFundedPerMw: pinnedUnitFunded);
        AssertEqual(ExactMoney.Parse("-85", Usd), secPassthrough, "secondary passthrough -1 MW on A->B = -85");
        if (secPassthrough == primaryBA.FundedAmount)
            throw new Exception("Sold passthrough entitlement must remain distinct from primary reversed-path ownership.");

        // 5. Validation gates on acquisition kind & quantity sign
        var pjm = PjmContract();
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 8, 1);
        var pay = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var grid = IsoFtrTouGridTerm.From(EptClock, IsoMarketContract.BuildTouMask("all_hours", 60, 0, 24, true), []);
        var src = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "24H", grid, EptClock, IsoFtrValuationPolicy.MarkToAuctionNodal,
            IsoFtrActualRuleTerm.PjmDayAheadReplay, [new(from, to, pay, null)], NeutralCalendars);
        var sink = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeB, "24H", grid, EptClock, IsoFtrValuationPolicy.MarkToAuctionNodal,
            IsoFtrActualRuleTerm.PjmDayAheadReplay, [new(from, to, pay, null)], NeutralCalendars);
        var paidAcq = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("500"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var zeroAcq = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var inst = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), sink, src, paidAcq);
        var arrInst = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), sink, src, zeroAcq);

        ExpectError("iso_ftr_primary_quantity", () => inst.ValidateTradeTerms(ExactDecimal.Parse("-1"), IsoFtrAcquisitionKind.PrimaryAuction, null, null));
        ExpectError("iso_ftr_primary_quantity", () => inst.ValidateTradeTerms(ExactDecimal.Parse("0"), IsoFtrAcquisitionKind.PrimaryAuction, null, null));
        ExpectError("iso_ftr_arr_cost", () => inst.ValidateTradeTerms(ExactDecimal.Parse("5"), IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost, null, null));
        arrInst.ValidateTradeTerms(ExactDecimal.Parse("5"), IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost, null, null);
        ExpectError("iso_ftr_settlement_basis", () => inst.ValidateTradeTerms(ExactDecimal.Parse("-1"), IsoFtrAcquisitionKind.SecondaryTransfer, null, null));
        ExpectError("iso_ftr_passthrough_pin", () => inst.ValidateTradeTerms(ExactDecimal.Parse("-1"), IsoFtrAcquisitionKind.SecondaryTransfer, IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough, null));
        inst.ValidateTradeTerms(ExactDecimal.Parse("-1"), IsoFtrAcquisitionKind.SecondaryTransfer, IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough, primaryABTrade);
        inst.ValidateTradeTerms(ExactDecimal.Parse("-1"), IsoFtrAcquisitionKind.SecondaryTransfer, IsoFtrEntitlementSettlementBasis.GrossTargetAllocation, null);
    }

    private static void CheckMarkToAuctionUnitBasisOracles()
    {
        // Oracle A: ERCOT per_mw_hour — 2 USD/MW-hour over 100 eligible PeakWD hours = 200 USD (40 remaining unsettled = 80 USD)
        var ercot = ErcotContract();
        var ercotFrom = new DateOnly(2026, 7, 1);
        // Select a clean sub-month window with exactly 100 PeakWD hours? Wait: 6 weekdays * 16 = 96; instead verify exact PeakWD hours on July 1..July 10 (7 weekdays ex Jul 3 = 6*16=96), OR construct exact 100h mask (5 days * 20h) OR verify exact July 2026 PeakWD + 40 remaining hours!
        // Let's test BOTH: exact 100-hour custom PeakWD window (2026-07-06..2026-07-11 = 5 weekdays × 20h = 100h -> 200 USD full, 40h remaining -> 80 USD) AND standard ERCOT PeakWD July 2026!
        var ercotTo100 = new DateOnly(2026, 7, 11);
        var ercotPay = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var mask20 = TimeOfUse.WeekdayBlock(60, 4, 24, false); // 5 weekdays * 20h = 100h exactly
        var ercotGrid100 = IsoFtrTouGridTerm.From(CptClock, mask20, []);
        var hours100 = ercot.CompileDayAheadIntervals(new DateOnly(2026, 7, 6), ercotTo100, CptClock, mask20, []);
        if (hours100.Length != 100) throw new Exception($"Expected 100 hours, got {hours100.Length}");

        var ercotAuction = new IsoAuctionDefinition(Guid.Parse("79100000-0000-0000-0000-000000000001"),
            "ercot", IsoAuctionKind.Monthly, "ERCOT-2026-07-M", 1, new DateOnly(2026, 7, 6), ercotTo100,
            new DateTimeOffset(2026, 6, 20, 18, 0, 0, TimeSpan.Zero), "cleared");
        var ercotSrcMark = new IsoAuctionClearingPrice(Guid.NewGuid(), ercotAuction.Id, "PeakWD", IsoRightType.Obligation,
            NodeA, null, null, ExactDecimal.Parse("1"), IsoPriceUnitBasis.PerMwHour, Usd, "SyntheticFixture", ShaA);
        var ercotSinkMark = new IsoAuctionClearingPrice(Guid.NewGuid(), ercotAuction.Id, "PeakWD", IsoRightType.Obligation,
            NodeB, null, null, ExactDecimal.Parse("3"), IsoPriceUnitBasis.PerMwHour, Usd, "SyntheticFixture", ShaA);
        // Sink - Source = 3 - 1 = 2 USD/MW-hour

        var srcMta = IsoFtrNodalMtaMark.Create(ercot, ercotSrcMark, ercotAuction, CptClock, mask20, [], UsdPerMwh);
        var sinkMta = IsoFtrNodalMtaMark.Create(ercot, ercotSinkMark, ercotAuction, CptClock, mask20, [], UsdPerMwh);

        var ercotSrcSideFull = new IsoNodeCongestionSide(Guid.NewGuid(), ercot, NodeA, "PeakWD", ercotGrid100, CptClock,
            IsoFtrValuationPolicy.MarkToAuctionNodal, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(new DateOnly(2026, 7, 6), ercotTo100, ercotPay, null)], NeutralCalendars,
            new IsoFtrNodeMarketBinding([], [new(new DateOnly(2026, 7, 6), ercotTo100, srcMta)]));
        var ercotSinkSideFull = new IsoNodeCongestionSide(Guid.NewGuid(), ercot, NodeB, "PeakWD", ercotGrid100, CptClock,
            IsoFtrValuationPolicy.MarkToAuctionNodal, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(new DateOnly(2026, 7, 6), ercotTo100, ercotPay, null)], NeutralCalendars,
            new IsoFtrNodeMarketBinding([], [new(new DateOnly(2026, 7, 6), ercotTo100, sinkMta)]));
        var zeroErcotAcq = new IsoFtrAcquisitionSide(Guid.NewGuid(), ercot, IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice,
            IsoPriceUnitBasis.PerMwHour, new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw),
            [new(new DateOnly(2026, 7, 6), ercotTo100, ercotPay, ExactRatio.One)], NeutralCalendars);
        var ercotInstFull = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), ercotSinkSideFull, ercotSrcSideFull, zeroErcotAcq);

        var snapBefore = EmptySnapshot(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        var ctxBefore = new SideValuationContext(snapBefore, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var fullBreak = ercotInstFull.EvaluateBreakdown(ctxBefore);
        AssertEqual(ExactMoney.Parse("200", Usd), fullBreak.TargetAllocationPv, "ERCOT per_mw_hour 2 * 100h = 200 USD");
        if (fullBreak.SettledHours != 0 || fullBreak.UnsettledHours != 100)
            throw new Exception($"Expected 0 settled / 100 unsettled, got {fullBreak.SettledHours}/{fullBreak.UnsettledHours}");

        // Now advance valuation past the first 60 hours (leaving 40 remaining unsettled hours at 2 USD/MW-hr = 80 USD)
        var batchId = Guid.NewGuid();
        var knownAt = new DateTimeOffset(2026, 7, 9, 12, 0, 0, TimeSpan.Zero);
        var valAt60 = hours100[59].End; // exactly 60 hours ended, 40 hours future!
        var srcActuals60 = hours100.Take(60).Select(h => new IsoFtrIntervalActualBinding(h.Start, h.End, new UnitPrice(ExactDecimal.Parse("1"), UsdPerMwh), h.Start.AddHours(-12), batchId, 1)).ToImmutableArray();
        var sinkActuals60 = hours100.Take(60).Select(h => new IsoFtrIntervalActualBinding(h.Start, h.End, new UnitPrice(ExactDecimal.Parse("4"), UsdPerMwh), h.Start.AddHours(-12), batchId, 1)).ToImmutableArray();
        // Actuals: 60 * (4 - 1) = 180 USD; Remaining 40 unsettled hours: 40 * (3 - 1) = 80 USD; Total = 260 USD
        var ercotSrcSidePartial = new IsoNodeCongestionSide(Guid.NewGuid(), ercot, NodeA, "PeakWD", ercotGrid100, CptClock,
            IsoFtrValuationPolicy.MarkToAuctionNodal, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(new DateOnly(2026, 7, 6), ercotTo100, ercotPay, null)], NeutralCalendars,
            new IsoFtrNodeMarketBinding(srcActuals60, [new(new DateOnly(2026, 7, 6), ercotTo100, srcMta)]));
        var ercotSinkSidePartial = new IsoNodeCongestionSide(Guid.NewGuid(), ercot, NodeB, "PeakWD", ercotGrid100, CptClock,
            IsoFtrValuationPolicy.MarkToAuctionNodal, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(new DateOnly(2026, 7, 6), ercotTo100, ercotPay, null)], NeutralCalendars,
            new IsoFtrNodeMarketBinding(sinkActuals60, [new(new DateOnly(2026, 7, 6), ercotTo100, sinkMta)]));
        var ercotInstPartial = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), ercotSinkSidePartial, ercotSrcSidePartial, zeroErcotAcq);
        var ctxPartial = new SideValuationContext(EmptySnapshot(valAt60, valAt60), new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var partialBreak = ercotInstPartial.EvaluateBreakdown(ctxPartial);
        AssertEqual(ExactMoney.Parse("260", Usd), partialBreak.TargetAllocationPv, "ERCOT 60h actual (180) + 40h MTA (80) = 260 USD");
        if (partialBreak.SettledHours != 60 || partialBreak.UnsettledHours != 40)
            throw new Exception($"Expected 60/40 hours, got {partialBreak.SettledHours}/{partialBreak.UnsettledHours}");

        // Oracle B: PJM per_mw_period — 3,520 USD/MW-month over 352 eligible OnPeak hours = 10 USD/MWh; 160 remaining unsettled hours = 1,600 USD
        var pjm = PjmContract();
        var pjmFrom = new DateOnly(2026, 7, 1);
        var pjmTo = new DateOnly(2026, 8, 1);
        var pjmPay = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var pjmOnPeak = IsoMarketContract.BuildTouMask("on_peak", 60, 7, 23, false);
        DateOnly[] pjmHolidays = [new(2026, 7, 3)]; // Jul 2026 has 23 weekdays - 1 holiday = 22 * 16 = 352 OnPeak hours!
        var pjmHours = pjm.CompileDayAheadIntervals(pjmFrom, pjmTo, EptClock, pjmOnPeak, pjmHolidays);
        if (pjmHours.Length != 352) throw new Exception($"Expected 352 PJM OnPeak hours in Jul 2026, got {pjmHours.Length}");
        var pjmGrid = IsoFtrTouGridTerm.From(EptClock, pjmOnPeak, pjmHolidays);

        var pjmAuction = new IsoAuctionDefinition(Guid.Parse("79100000-0000-0000-0000-000000000002"),
            "pjm", IsoAuctionKind.Monthly, "PJM-2026-07-M", 1, pjmFrom, pjmTo,
            new DateTimeOffset(2026, 6, 20, 18, 0, 0, TimeSpan.Zero), "cleared");
        var pjmSrcMark = new IsoAuctionClearingPrice(Guid.NewGuid(), pjmAuction.Id, "OnPeak", IsoRightType.Obligation,
            NodeA, null, null, ExactDecimal.Parse("704"), IsoPriceUnitBasis.PerMwPeriod, Usd, "SyntheticFixture", ShaA); // 704 / 352 = 2 USD/MWh
        var pjmSinkMark = new IsoAuctionClearingPrice(Guid.NewGuid(), pjmAuction.Id, "OnPeak", IsoRightType.Obligation,
            NodeB, null, null, ExactDecimal.Parse("4224"), IsoPriceUnitBasis.PerMwPeriod, Usd, "SyntheticFixture", ShaA); // 4224 / 352 = 12 USD/MWh -> net 3520 / 352 = 10 USD/MWh

        var pjmSrcMta = IsoFtrNodalMtaMark.Create(pjm, pjmSrcMark, pjmAuction, EptClock, pjmOnPeak, pjmHolidays, UsdPerMwh);
        var pjmSinkMta = IsoFtrNodalMtaMark.Create(pjm, pjmSinkMark, pjmAuction, EptClock, pjmOnPeak, pjmHolidays, UsdPerMwh);
        AssertEqual(ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("2"), UsdPerMwh)), pjmSrcMta.NormalizedHourlyRate, "PJM src MTA 704/352 = 2");
        AssertEqual(ExactUnitPrice.FromPrice(new UnitPrice(ExactDecimal.Parse("12"), UsdPerMwh)), pjmSinkMta.NormalizedHourlyRate, "PJM sink MTA 4224/352 = 12");

        // 192 settled hours at 0 spread actuals + 160 remaining unsettled hours at 10 USD/MWh = 1,600 USD
        var valAt192 = pjmHours[191].End;
        var pjmZeroActuals = pjmHours.Take(192).Select(h => new IsoFtrIntervalActualBinding(h.Start, h.End, new UnitPrice(ExactDecimal.Parse("0"), UsdPerMwh), h.Start.AddHours(-12), batchId, 1)).ToImmutableArray();
        var pjmSrcSide = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "OnPeak", pjmGrid, EptClock,
            IsoFtrValuationPolicy.MarkToAuctionNodal, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(pjmFrom, pjmTo, pjmPay, null)], NeutralCalendars,
            new IsoFtrNodeMarketBinding(pjmZeroActuals, [new(pjmFrom, pjmTo, pjmSrcMta)]));
        var pjmSinkSide = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeB, "OnPeak", pjmGrid, EptClock,
            IsoFtrValuationPolicy.MarkToAuctionNodal, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(pjmFrom, pjmTo, pjmPay, null)], NeutralCalendars,
            new IsoFtrNodeMarketBinding(pjmZeroActuals, [new(pjmFrom, pjmTo, pjmSinkMta)]));
        var pjmZeroAcq = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw), [new(pjmFrom, pjmTo, pjmPay, ExactRatio.One)], NeutralCalendars);
        var pjmInst = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), pjmSinkSide, pjmSrcSide, pjmZeroAcq);
        var pjmCtx = new SideValuationContext(EmptySnapshot(valAt192, valAt192), new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var pjmBreak = pjmInst.EvaluateBreakdown(pjmCtx);
        AssertEqual(ExactMoney.Parse("1600", Usd), pjmBreak.TargetAllocationPv, "PJM 160 remaining OnPeak hours * (3520/352) = 1,600 USD");

        // Refuse missing MTA mark under mark_to_auction_nodal_v1
        var unboundSide = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "OnPeak", pjmGrid, EptClock,
            IsoFtrValuationPolicy.MarkToAuctionNodal, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(pjmFrom, pjmTo, pjmPay, null)], NeutralCalendars, marketBinding: null);
        ExpectError("iso_ftr_mta_missing", () => unboundSide.PV(new SideValuationContext(EmptySnapshot(new DateTimeOffset(2026, 6, 25, 12, 0, 0, TimeSpan.Zero)), new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted))));
    }

    private static void CheckPjmDstProRataAndDayAheadReplay()
    {
        var pjm = PjmContract();
        var mask24 = IsoMarketContract.BuildTouMask("all_hours", 60, 0, 24, true);
        var grid24 = IsoFtrTouGridTerm.From(EptClock, mask24, []);

        // Spring-forward March 2026: 31 * 24 - 1 = 743 hours (2026-03-08 has 23h)
        // Fall-back November 2026: 30 * 24 + 1 = 721 hours (2026-11-01 has 25h)
        var marFrom = new DateOnly(2026, 3, 1);
        var marTo = new DateOnly(2026, 4, 1);
        var novFrom = new DateOnly(2026, 11, 1);
        var novTo = new DateOnly(2026, 12, 1);

        var marHours = pjm.CompileDayAheadIntervals(marFrom, marTo, EptClock, mask24, []);
        var novHours = pjm.CompileDayAheadIntervals(novFrom, novTo, EptClock, mask24, []);
        if (marHours.Length != 743 || novHours.Length != 721)
            throw new Exception($"Unexpected DST month hours: Mar={marHours.Length}, Nov={novHours.Length}");

        var marSrcCurve = MakeCurveRequest("pjm_mar_src", marFrom, marTo, Guid.Parse("75100000-0000-0000-0000-000000000001"));
        var marSinkCurve = MakeCurveRequest("pjm_mar_sink", marFrom, marTo, Guid.Parse("75100000-0000-0000-0000-000000000002"));
        var marPay = new DateTimeOffset(2026, 4, 10, 0, 0, 0, TimeSpan.Zero);

        // Partial-month DA fixing via pjm_da_normal_release_replay_v1:
        // At 2026-03-09 14:00 EPT (18:00Z, after 13:30 EPT DA release for 2026-03-10), Mar 1..Mar 10 (including 23h spring-forward Mar 8) = 9*24 + 23 = 239 hours are DA-released!
        // Remaining 743 - 239 = 504 hours (Mar 11..Mar 31) stay on forward curves at spread 5.
        var batchId = Guid.NewGuid();
        var valAt = EptClock.AtLocal(new DateOnly(2026, 3, 9), new TimeOnly(14, 0)).ToUniversalTime();
        var daReleasedCount = marHours.Count(h => h.OperatingDate <= new DateOnly(2026, 3, 10));
        if (daReleasedCount != 239) throw new Exception($"Expected 239 DA-released hours through Mar 10 (23h DST Mar 8), got {daReleasedCount}");
        var srcActuals = marHours.Take(daReleasedCount).Select(h => new IsoFtrIntervalActualBinding(h.Start, h.End, new UnitPrice(ExactDecimal.Parse("2"), UsdPerMwh), valAt.AddMinutes(-15), batchId, 1)).ToImmutableArray();
        var sinkActuals = marHours.Take(daReleasedCount).Select(h => new IsoFtrIntervalActualBinding(h.Start, h.End, new UnitPrice(ExactDecimal.Parse("17"), UsdPerMwh), valAt.AddMinutes(-15), batchId, 1)).ToImmutableArray();

        var srcSide = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "24H", grid24, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.PjmDayAheadReplay,
            [new(marFrom, marTo, marPay, marSrcCurve)], NeutralCalendars, new IsoFtrNodeMarketBinding(srcActuals, []));
        var sinkSide = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeB, "24H", grid24, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.PjmDayAheadReplay,
            [new(marFrom, marTo, marPay, marSinkCurve)], NeutralCalendars, new IsoFtrNodeMarketBinding(sinkActuals, []));
        var acqSide = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("3000"), UsdPerMw),
            [new(marFrom, marTo, marPay, ExactRatio.One)], NeutralCalendars);
        var inst = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), sinkSide, srcSide, acqSide);

        var (build, _) = BuildCurveMarket(valAt, [
            (marSrcCurve, marFrom, marTo, ExactDecimal.Parse("3")),
            (marSinkCurve, marFrom, marTo, ExactDecimal.Parse("8")), // forward spread = 5
        ]);
        var ctx = new SideValuationContext(build, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var brk = inst.EvaluateBreakdown(ctx);
        // Expected target = 239 * 15 + 504 * 5 = 3585 + 2520 = 6105; Acq = 3000; Net = 3105
        AssertEqual(ExactMoney.Parse("6105", Usd), brk.TargetAllocationPv, "PJM spring-forward DA replay + forward target");
        AssertEqual(ExactMoney.Parse("3000", Usd), brk.AcquisitionCostPv, "PJM acquisition cost");
        AssertEqual(ExactMoney.Parse("3105", Usd), brk.NetPresentValue, "PJM net PV");
        if (brk.SettledHours != 239 || brk.UnsettledHours != 504)
            throw new Exception($"Expected 239 settled (D-1 13:30 EPT DA release) / 504 unsettled, got {brk.SettledHours}/{brk.UnsettledHours}");

        // Fully fixed past month drops forward curve from DependenciesAt!
        var snapAfter = EmptySnapshot(marHours[^1].End.AddDays(2));
        if (srcSide.DependenciesAt(snapAfter).Length != 0)
            throw new Exception("Fully fixed past month must declare zero live forward curve dependencies.");

        // Missing past-due actual refuses with interval_actual_missing
        var missingActualSide = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "24H", grid24, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.PjmDayAheadReplay,
            [new(marFrom, marTo, marPay, marSrcCurve)], NeutralCalendars, new IsoFtrNodeMarketBinding([], []));
        ExpectError("interval_actual_missing", () => missingActualSide.PV(ctx));

        // Multi-month pro-rata monthly billing across Jul + Aug 2026 (24H: 744 + 744 = 1488 hours -> exact 1/2 each)
        var proRata = IsoFtrAcquisitionSide.BuildProRataMonthlyInstallments(
            pjm, new DateOnly(2026, 7, 1), new DateOnly(2026, 9, 1), EptClock, mask24, [], paymentLagDays: 10);
        if (proRata.Length != 2 || proRata[0].Allocation != new ExactRatio(1, 2) || proRata[1].Allocation != new ExactRatio(1, 2))
            throw new Exception("Expected exact 1/2 and 1/2 pro-rata monthly allocations across Jul & Aug 2026.");
    }

    private static void CheckErcotUpfrontPaidInvoiceAndPeakPartitions()
    {
        var ercot = ErcotContract();
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 8, 1);
        DateOnly[] holidays = [new(2026, 7, 3)];
        var peakWd = IsoMarketContract.BuildTouMask("on_peak", 60, 6, 22, false);
        var peakWe = IsoMarketContract.BuildTouMask("weekend_on_peak", 60, 6, 22, false);
        var offPeak = IsoMarketContract.BuildTouMask("night_off_peak", 60, 6, 22, false);
        var wdHours = ercot.CompileDayAheadIntervals(from, to, CptClock, peakWd, holidays).Length;
        var weHours = ercot.CompileDayAheadIntervals(from, to, CptClock, peakWe, holidays).Length;
        var opHours = ercot.CompileDayAheadIntervals(from, to, CptClock, offPeak, holidays).Length;
        if (wdHours + weHours + opHours != 744)
            throw new Exception($"ERCOT 3-way disjoint partition must sum to 744h in July 2026, got {wdHours}+{weHours}+{opHours}");

        // Upfront invoice due 2026-06-25 (BEFORE delivery start 2026-07-01!)
        var invoiceDue = new DateTimeOffset(2026, 6, 25, 0, 0, 0, TimeSpan.Zero);
        var settlePay = new DateTimeOffset(2026, 8, 5, 0, 0, 0, TimeSpan.Zero);
        var gridWd = IsoFtrTouGridTerm.From(CptClock, peakWd, holidays);
        var srcCurve = MakeCurveRequest("ercot_spp_a", from, to, Guid.Parse("75200000-0000-0000-0000-000000000001"));
        var sinkCurve = MakeCurveRequest("ercot_spp_b", from, to, Guid.Parse("75200000-0000-0000-0000-000000000002"));

        var srcSide = new IsoNodeCongestionSide(Guid.Parse("76200000-0000-0000-0000-000000000001"),
            ercot, NodeA, "PeakWD", gridWd, CptClock, IsoFtrValuationPolicy.NodalCongestionCurve,
            IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, settlePay, srcCurve)], NeutralCalendars);
        var sinkSide = new IsoNodeCongestionSide(Guid.Parse("76200000-0000-0000-0000-000000000002"),
            ercot, NodeB, "PeakWD", gridWd, CptClock, IsoFtrValuationPolicy.NodalCongestionCurve,
            IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, settlePay, sinkCurve)], NeutralCalendars);
        // 2 USD/MW-hour * wdHours per MW total upfront invoice
        var totalUpfrontPerMw = ExactDecimal.Parse((2 * wdHours).ToString(System.Globalization.CultureInfo.InvariantCulture));
        var acqSide = new IsoFtrAcquisitionSide(Guid.Parse("76200000-0000-0000-0000-000000000003"),
            ercot, IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice, IsoPriceUnitBasis.PerMwHour,
            new UnitPrice(totalUpfrontPerMw, UsdPerMw), [new(from, to, invoiceDue, ExactRatio.One)], NeutralCalendars);
        var inst = IsoTransmissionRightInstrument.CreateNodal(Guid.Parse("77200000-0000-0000-0000-000000000001"), sinkSide, srcSide, acqSide);

        var tradeId = Guid.Parse("78200000-0000-0000-0000-000000000001");
        var bindingId = Guid.Parse("78200000-0000-0000-0000-000000000002");
        var qty10 = new Quantity(ExactDecimal.Parse("10"), Mw);
        var trade = new Trade(tradeId, Book1, [new TradeInstrument(bindingId, inst, qty10)]);

        // Unpaid before invoice due date (2026-06-20): Target = 5 * wdHours, Acq = 2 * wdHours -> Net = 3 * wdHours per MW
        var beforeDue = new DateTimeOffset(2026, 6, 20, 12, 0, 0, TimeSpan.Zero);
        var (buildBefore, _) = BuildCurveMarket(beforeDue, [
            (srcCurve, from, to, ExactDecimal.Parse("10")),
            (sinkCurve, from, to, ExactDecimal.Parse("15")),
        ]);
        var ctxBefore = new SideValuationContext(buildBefore, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var unpaidBreak = inst.EvaluateBreakdown(ctxBefore);
        AssertEqual(ExactMoney.Parse((5 * wdHours).ToString(System.Globalization.CultureInfo.InvariantCulture), Usd), unpaidBreak.TargetAllocationPv, "ERCOT target PV");
        AssertEqual(ExactMoney.Parse((2 * wdHours).ToString(System.Globalization.CultureInfo.InvariantCulture), Usd), unpaidBreak.AcquisitionCostPv, "ERCOT unpaid upfront PV");
        AssertEqual(ExactMoney.Parse((3 * wdHours).ToString(System.Globalization.CultureInfo.InvariantCulture), Usd), unpaidBreak.NetPresentValue, "ERCOT net unpaid PV");

        // Now mark upfront invoice PAID on 2026-06-25 and value on 2026-06-28 (still before delivery starts!)
        var detId = Guid.Parse("78200000-0000-0000-0000-000000000010");
        var paidAt = new DateTimeOffset(2026, 6, 25, 16, 0, 0, TimeSpan.Zero);
        var (buildAtPay, _) = BuildCurveMarket(invoiceDue, [
            (srcCurve, from, to, ExactDecimal.Parse("10")),
            (sinkCurve, from, to, ExactDecimal.Parse("15")),
        ]);
        var ctxAtPay = new SideValuationContext(buildAtPay, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var finalDet = FinalSidePayment.Determine(detId, trade, bindingId, membership: 2, payment: 0, ctxAtPay);
        // Trade has 10 MW * -1 coefficient on AcquisitionSide -> cash outflow is -(10 * 2 * wdHours)
        var paidCash = ExactMoney.Parse((-10 * 2 * wdHours).ToString(System.Globalization.CultureInfo.InvariantCulture), Usd);
        var alloc = new SideCashAllocation(Guid.NewGuid(), detId, paidAt, paidAt, paidCash);
        var sideState = new PaymentSideState(trade, bindingId, membership: 2, [finalDet], [alloc], PaymentSideState.Policy);
        var bindingState = new CashflowBindingValuation(tradeId, bindingId, qty10, [sideState]);

        var afterDue = new DateTimeOffset(2026, 6, 28, 12, 0, 0, TimeSpan.Zero);
        var (buildAfter, _) = BuildCurveMarket(afterDue, [
            (srcCurve, from, to, ExactDecimal.Parse("10")),
            (sinkCurve, from, to, ExactDecimal.Parse("15")),
        ]);
        var ctxAfter = new SideValuationContext(buildAfter, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted))
            .WithBindingState(bindingState);
        var paidBreak = inst.EvaluateBreakdown(ctxAfter);
        AssertEqual(ExactMoney.Parse("0", Usd), paidBreak.AcquisitionCostPv, "Paid upfront ERCOT invoice drops AcquisitionCostPv to 0");
        AssertEqual(ExactMoney.Parse((5 * wdHours).ToString(System.Globalization.CultureInfo.InvariantCulture), Usd), paidBreak.NetPresentValue, "Remaining liquidation PV equals pure TargetAllocationPv");
    }

    private static void CheckNyisoInvertedSignValuationAndRisk()
    {
        var nyiso = NyisoContract();
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 8, 1);
        var pay = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var mask24 = IsoMarketContract.BuildTouMask("all_hours", 60, 0, 24, true);
        var grid24 = IsoFtrTouGridTerm.From(EptClock, mask24, []);
        var srcCurve = MakeCurveRequest("nyiso_cong_a", from, to, Guid.Parse("75300000-0000-0000-0000-000000000001"));
        var sinkCurve = MakeCurveRequest("nyiso_cong_b", from, to, Guid.Parse("75300000-0000-0000-0000-000000000002"));

        var srcSide = new IsoNodeCongestionSide(Guid.Parse("76300000-0000-0000-0000-000000000001"),
            nyiso, NodeA, "24H", grid24, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve,
            IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, pay, srcCurve)], NeutralCalendars);
        var sinkSide = new IsoNodeCongestionSide(Guid.Parse("76300000-0000-0000-0000-000000000002"),
            nyiso, NodeB, "24H", grid24, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve,
            IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, pay, sinkCurve)], NeutralCalendars);
        var acqSide = new IsoFtrAcquisitionSide(Guid.Parse("76300000-0000-0000-0000-000000000003"),
            nyiso, IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice, IsoPriceUnitBasis.PerMwPeriod,
            new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var inst = IsoTransmissionRightInstrument.CreateNodal(Guid.Parse("77300000-0000-0000-0000-000000000001"), sinkSide, srcSide, acqSide);

        var valAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        // NYISO: Source = 10, Sink = 4 -> -(4 - 10) = +6 USD/MWh over 744 hours = +4464 USD per MW; 5 MW -> +22,320 USD
        var (build, model) = BuildCurveMarket(valAt, [
            (srcCurve, from, to, ExactDecimal.Parse("10")),
            (sinkCurve, from, to, ExactDecimal.Parse("4")),
        ]);
        var trade = new Trade(Guid.NewGuid(), Book1, [new TradeInstrument(Guid.NewGuid(), inst, new Quantity(ExactDecimal.Parse("5"), Mw))]);
        var portfolio = ValuationPortfolio.FromTrades([trade], new ValuationSetup(
            ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty,
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted)));
        var prepared = RiskEngine.Prepare(model, build.Snapshot, [portfolio]);
        var bumps = prepared.Factors.Select(f => new QuoteBump(f.Input, f.Quote, f.Unit, ExactDecimal.Parse("1"), QuoteBump.Convention)).ToImmutableArray();
        var run = RiskEngine.CalculateExact(prepared, bumps, RiskEngine.ExactNumericalPolicy);

        AssertEqual(ExactMoney.Parse("22320", Usd), run.Groups[0].BaseValues.Single().Value, "NYISO TCC base PV = 5 * 744 * 6 = 22320");
        var srcFactor = prepared.Factors.Single(f => f.Contract == srcCurve.Contract);
        var sinkFactor = prepared.Factors.Single(f => f.Contract == sinkCurve.Contract);
        var srcSens = run.Groups[0].Factors.Single(s => s.Bump.Input == srcFactor.Input).Totals.Single().Values;
        var sinkSens = run.Groups[0].Factors.Single(s => s.Bump.Input == sinkFactor.Input).Totals.Single().Values;
        // Bumping Source congestion +1 increases -(Sink - Source) by +1 * 5 * 744 = +3720!
        AssertEqual(ExactMoney.Parse("3720", Usd), srcSens.UpPnl, "NYISO Source +1 bump = +3720");
        // Bumping Sink congestion +1 decreases -(Sink - Source) by -1 * 5 * 744 = -3720!
        AssertEqual(ExactMoney.Parse("-3720", Usd), sinkSens.UpPnl, "NYISO Sink +1 bump = -3720");
    }

    private static void CheckPathSpreadZeroNodalDependency()
    {
        var pjm = PjmContract();
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 8, 1);
        var pay = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var mask = IsoMarketContract.BuildTouMask("on_peak", 60, 7, 23, false);
        DateOnly[] holidays = [new(2026, 7, 3)];
        var grid = IsoFtrTouGridTerm.From(EptClock, mask, holidays);
        var pathCurve = MakeCurveRequest("pjm_corridor_ab", from, to, Guid.Parse("75400000-0000-0000-0000-000000000001"));

        var pathSide = new IsoPathCongestionSide(Guid.NewGuid(), pjm, NodeA, NodeB, "OnPeak", grid, EptClock,
            IsoFtrActualRuleTerm.PjmDayAheadReplay, [new(from, to, pay, pathCurve)], NeutralCalendars);
        var acqSide = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("1000"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var inst = IsoTransmissionRightInstrument.CreatePathSpread(Guid.NewGuid(), pathSide, acqSide);

        if (inst.Dependencies.Length != 1 || inst.Dependencies[0] != pathCurve)
            throw new Exception("Path-spread FTR must declare only its explicit corridor spread curve and zero nodal dependencies.");

        var valAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var (build, model) = BuildCurveMarket(valAt, [(pathCurve, from, to, ExactDecimal.Parse("10"))]);
        var trade = new Trade(Guid.NewGuid(), Book1, [new TradeInstrument(Guid.NewGuid(), inst, new Quantity(ExactDecimal.Parse("2"), Mw))]);
        var portfolio = ValuationPortfolio.FromTrades([trade], new ValuationSetup(
            ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty,
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted)));
        var prepared = RiskEngine.Prepare(model, build.Snapshot, [portfolio]);
        if (prepared.Factors.Length != 1 || prepared.Factors[0].Contract != pathCurve.Contract)
            throw new Exception("Path-spread risk must expose exactly one corridor factor.");
        var f = prepared.Factors[0];
        var run = RiskEngine.CalculateExact(prepared, [new QuoteBump(f.Input, f.Quote, f.Unit, ExactDecimal.Parse("1"), QuoteBump.Convention)], RiskEngine.ExactNumericalPolicy);
        // Base = 2 * (352 * 10 - 1000) = 2 * 2520 = 5040; Up +1 = +2 * 352 = +704
        AssertEqual(ExactMoney.Parse("5040", Usd), run.Groups[0].BaseValues.Single().Value, "path-spread base PV");
        AssertEqual(ExactMoney.Parse("704", Usd), run.Groups[0].Factors.Single().Totals.Single().Values.UpPnl, "path-spread +1 bump");
    }

    private static void CheckCrossBookAndCrossPathD516Reuse()
    {
        var pjm = PjmContract();
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 8, 1);
        var pay = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var mask = IsoMarketContract.BuildTouMask("on_peak", 60, 7, 23, false);
        DateOnly[] holidays = [new(2026, 7, 3)]; // 352 OnPeak hours
        var grid = IsoFtrTouGridTerm.From(EptClock, mask, holidays);

        var cA = MakeCurveRequest("pjm_n_a", from, to, Guid.Parse("75500000-0000-0000-0000-000000000001"));
        var cB = MakeCurveRequest("pjm_n_b", from, to, Guid.Parse("75500000-0000-0000-0000-000000000002"));
        var cC = MakeCurveRequest("pjm_n_c", from, to, Guid.Parse("75500000-0000-0000-0000-000000000003"));
        var cD = MakeCurveRequest("pjm_n_d", from, to, Guid.Parse("75500000-0000-0000-0000-000000000004"));

        var sideA = new IsoNodeCongestionSide(Guid.Parse("76500000-0000-0000-0000-000000000001"), pjm, NodeA, "OnPeak", grid, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.PjmDayAheadReplay, [new(from, to, pay, cA)], NeutralCalendars);
        var sideB = new IsoNodeCongestionSide(Guid.Parse("76500000-0000-0000-0000-000000000002"), pjm, NodeB, "OnPeak", grid, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.PjmDayAheadReplay, [new(from, to, pay, cB)], NeutralCalendars);
        var sideC = new IsoNodeCongestionSide(Guid.Parse("76500000-0000-0000-0000-000000000003"), pjm, NodeC, "OnPeak", grid, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.PjmDayAheadReplay, [new(from, to, pay, cC)], NeutralCalendars);
        var sideD = new IsoNodeCongestionSide(Guid.Parse("76500000-0000-0000-0000-000000000004"), pjm, NodeD, "OnPeak", grid, EptClock, IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.PjmDayAheadReplay, [new(from, to, pay, cD)], NeutralCalendars);

        var acq1 = new IsoFtrAcquisitionSide(Guid.Parse("76500000-0000-0000-0000-000000000011"), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment, IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("500"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var acq2 = new IsoFtrAcquisitionSide(Guid.Parse("76500000-0000-0000-0000-000000000012"), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment, IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("600"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var acq3 = new IsoFtrAcquisitionSide(Guid.Parse("76500000-0000-0000-0000-000000000013"), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment, IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("700"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);

        var instAB = IsoTransmissionRightInstrument.CreateNodal(Guid.Parse("77500000-0000-0000-0000-000000000001"), sideB, sideA, acq1);
        var instABDuplicateId = IsoTransmissionRightInstrument.CreateNodal(Guid.Parse("77500000-0000-0000-0000-000000000099"), sideB, sideA, acq1);

        // Gate 1 & 4: InstrumentIdentityMap.Intern / Retain
        var idMap = new InstrumentIdentityMap(CatalogId);
        var retained = idMap.Retain(instAB);
        if (!ReferenceEquals(retained, instAB)) throw new Exception("Retain must return the canonical instrument instance.");
        ExpectError("instrument_identity", () => idMap.Retain(instABDuplicateId));
        var interned = idMap.Intern(instABDuplicateId);
        if (interned.Id != instAB.Id) throw new Exception("Intern must deduplicate equivalent economic terms to the first instrument_id.");

        // Gate 5A: Two books holding identical (PJM, A->B, OnPeak, Term, AcquisitionPrice) -> UnitPricerCalls == 1!
        var valAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var (build, model) = BuildCurveMarket(valAt, [
            (cA, from, to, ExactDecimal.Parse("2")),
            (cB, from, to, ExactDecimal.Parse("7")),
            (cC, from, to, ExactDecimal.Parse("11")),
            (cD, from, to, ExactDecimal.Parse("14")),
        ]);
        var tradeBook1 = new Trade(Guid.NewGuid(), Book1, [new TradeInstrument(Guid.NewGuid(), instAB, new Quantity(ExactDecimal.Parse("10"), Mw))]);
        var tradeBook2 = new Trade(Guid.NewGuid(), Book2, [new TradeInstrument(Guid.NewGuid(), instAB, new Quantity(ExactDecimal.Parse("-4"), Mw))]);
        var crossBookPortfolio = ValuationPortfolio.FromTrades([tradeBook1, tradeBook2], new ValuationSetup(
            ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty,
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted)));
        var crossRun = RiskEngine.CalculateExact(RiskEngine.Prepare(model, build.Snapshot, [crossBookPortfolio]), [], RiskEngine.ExactNumericalPolicy);
        if (crossRun.Work.UnitPricerCalls != 1)
            throw new Exception($"D516 cross-book reuse requires UnitPricerCalls == 1, got {crossRun.Work.UnitPricerCalls}.");
        // Unit PV = 352 * (7 - 2) - 500 = 1760 - 500 = 1260; Book1 = +12600, Book2 = -5040
        AssertEqual(ExactMoney.Parse("12600", Usd), crossRun.Groups[0].BaseValues.Single(b => b.BookId == Book1).Value, "Book1 scaled PV");
        AssertEqual(ExactMoney.Parse("-5040", Usd), crossRun.Groups[0].BaseValues.Single(b => b.BookId == Book2).Value, "Book2 scaled PV");

        // Gate 5B: Three paths A->C (+10 MW), B->C (+5 MW), C->D (+8 MW) reuse single IsoNodeCongestionSide(C) ONCE per scenario!
        var instAC = IsoTransmissionRightInstrument.CreateNodal(Guid.Parse("77500000-0000-0000-0000-000000000011"), sideC, sideA, acq1);
        var instBC = IsoTransmissionRightInstrument.CreateNodal(Guid.Parse("77500000-0000-0000-0000-000000000012"), sideC, sideB, acq2);
        var instCD = IsoTransmissionRightInstrument.CreateNodal(Guid.Parse("77500000-0000-0000-0000-000000000013"), sideD, sideC, acq3);

        var tAC = new Trade(Guid.NewGuid(), Book1, [new TradeInstrument(Guid.NewGuid(), instAC, new Quantity(ExactDecimal.Parse("10"), Mw))]);
        var tBC = new Trade(Guid.NewGuid(), Book2, [new TradeInstrument(Guid.NewGuid(), instBC, new Quantity(ExactDecimal.Parse("5"), Mw))]);
        var tCD = new Trade(Guid.NewGuid(), Book2, [new TradeInstrument(Guid.NewGuid(), instCD, new Quantity(ExactDecimal.Parse("8"), Mw))]);
        var multiPathPortfolio = ValuationPortfolio.FromTrades([tAC, tBC, tCD], new ValuationSetup(
            ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty,
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted)));

        var prepared = RiskEngine.Prepare(model, build.Snapshot, [multiPathPortfolio]);
        var baseOnly = RiskEngine.CalculateExact(prepared, [], RiskEngine.ExactNumericalPolicy);
        // 3 instruments × 3 sides = 9 memberships, but sideC appears 3 times -> shared Side cache evaluates sideC ONCE: 4 node Sides + 3 acq Sides = 7!
        if (baseOnly.Work.UnitPricerCalls != 3)
            throw new Exception($"Expected 3 unique instruments, got {baseOnly.Work.UnitPricerCalls}.");
        if (baseOnly.Work.UniqueSideCalculations != 7)
            throw new Exception($"Expected 7 unique Side evaluations (sideC reused across A->C, B->C, C->D), got {baseOnly.Work.UniqueSideCalculations}.");

        // Generic RiskEngine shock on Node C (+1 USD/MWh) -> exact signed nodal Delta = (+10 + 5 - 8) * 352 = +7 * 352 = +2464!
        var factorC = prepared.Factors.Single(f => f.Contract == cC.Contract);
        var run = RiskEngine.CalculateExact(prepared, [new QuoteBump(factorC.Input, factorC.Quote, factorC.Unit, ExactDecimal.Parse("1"), QuoteBump.Convention)], RiskEngine.ExactNumericalPolicy);
        // 3 scenarios (base + up + down) × 7 unique Sides = 21 total Side evaluations (not 27!)
        if (run.Work.UniqueSideCalculations != 21)
            throw new Exception($"Expected 21 unique Side evaluations across base/up/down scenarios, got {run.Work.UniqueSideCalculations}.");
        var byBook = run.Groups[0].Factors.Single(s => s.Bump.Input == factorC.Input).Totals.ToDictionary(t => t.BookId, t => t.Values);
        // Book1 holds A->C (+10 MW on C sink): +10 * 352 = +3520
        // Book2 holds B->C (+5 MW on C sink) and C->D (-8 MW on C source): -3 * 352 = -1056
        // Portfolio net = +3520 - 1056 = +2464
        AssertEqual(ExactMoney.Parse("3520", Usd), byBook[Book1].UpPnl, "Book1 Node C +1 bump = +3520");
        AssertEqual(ExactMoney.Parse("-1056", Usd), byBook[Book2].UpPnl, "Book2 Node C +1 bump = -1056");
        AssertEqual(ExactMoney.Parse("2464", Usd), byBook[Book1].UpPnl.Add(byBook[Book2].UpPnl), "Portfolio net signed nodal delta on Node C = (+10 + 5 - 8) * 352 = +2464");
        AssertEqual(ExactMoney.Parse("-2464", Usd), byBook[Book1].DownPnl.Add(byBook[Book2].DownPnl), "Portfolio down bump on Node C = -2464");
    }

    private static void CheckHardeningInvariants()
    {
        var pjm = PjmContract();
        var mask5x16 = IsoMarketContract.BuildTouMask("on_peak", 60, 7, 23, false);
        var mask24 = IsoMarketContract.BuildTouMask("all_hours", 60, 0, 24, true);
        DateOnly[] julHolidays = [new(2026, 7, 3)];

        // 1. Structural value equality & GetHashCode on separately constructed IsoFtrTouGridTerm
        var grid1 = IsoFtrTouGridTerm.From(EptClock, mask5x16, julHolidays);
        var grid2 = IsoFtrTouGridTerm.From(EptClock, mask5x16, [new DateOnly(2026, 7, 3)]);
        var gridDiff = IsoFtrTouGridTerm.From(EptClock, mask5x16, []);
        if (grid1 != grid2 || !grid1.Equals(grid2) || grid1.GetHashCode() != grid2.GetHashCode())
            throw new Exception("Separately constructed identical IsoFtrTouGridTerm values must compare equal with matching hash codes.");
        if (grid1 == gridDiff)
            throw new Exception("IsoFtrTouGridTerm values with distinct holidays must not compare equal.");

        // 2. TOU-weighted daily pro-rata installments skip 0-hour holidays/weekends and weight DST days exactly
        // 2026-07-01 (Wed) .. 2026-07-08 (excl.): Wed Jul 1, Thu Jul 2, [Fri Jul 3 holiday], [Sat Jul 4], [Sun Jul 5], Mon Jul 6, Tue Jul 7 -> 4 active days, 1/4 each
        var daily5x16 = IsoFtrAcquisitionSide.BuildProRataDailyInstallments(
            pjm, new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 8), EptClock, mask5x16, julHolidays, paymentLagDays: 5);
        if (daily5x16.Length != 4)
            throw new Exception($"Expected 4 active 5x16 daily installments (skipping Jul 3 holiday and Jul 4-5 weekend), got {daily5x16.Length}");
        foreach (var inst in daily5x16)
        {
            if (inst.Allocation != new ExactRatio(1, 4))
                throw new Exception($"Expected 1/4 daily allocation on uniform 16h weekdays, got {inst.Allocation}");
        }
        // DST spring-forward Mar 7 (24h) + Mar 8 (23h) + Mar 9 (24h) = 71h total -> exact 24/71, 23/71, 24/71
        var dailyDst = IsoFtrAcquisitionSide.BuildProRataDailyInstallments(
            pjm, new DateOnly(2026, 3, 7), new DateOnly(2026, 3, 10), EptClock, mask24, [], paymentLagDays: 3);
        if (dailyDst.Length != 3
            || dailyDst[0].Allocation != new ExactRatio(24, 71)
            || dailyDst[1].Allocation != new ExactRatio(23, 71)
            || dailyDst[2].Allocation != new ExactRatio(24, 71))
            throw new Exception("Expected exact DST daily weights 24/71, 23/71, 24/71 across spring-forward.");

        // 3. AcquisitionSide explicit DeliveryFrom/DeliveryTo distinguishes different contract windows with identical installment spans
        var pay = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);
        var acqWinA = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataDailyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("400"), UsdPerMw), daily5x16, NeutralCalendars,
            new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 8));
        var acqWinB = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataDailyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("400"), UsdPerMw), daily5x16, NeutralCalendars,
            new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 9));
        if (acqWinA.DeliveryFrom != new DateOnly(2026, 7, 1) || acqWinA.DeliveryTo != new DateOnly(2026, 7, 8))
            throw new Exception("AcquisitionSide must preserve explicit contract DeliveryFrom/DeliveryTo.");
        if (acqWinA.DeliveryTo == acqWinB.DeliveryTo)
            throw new Exception("Distinct acquisition contract DeliveryTo must remain distinct.");

        // 4. Duplicate actual Start refusal in DependenciesAt and Evaluate for both Node and Path sides
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 7, 3);
        var grid = IsoFtrTouGridTerm.From(EptClock, mask5x16, []);
        var hours = pjm.CompileDayAheadIntervals(from, to, EptClock, mask5x16, []);
        var h0 = hours[0];
        var batchId = Guid.NewGuid();
        var dupActuals = ImmutableArray.Create(
            new IsoFtrIntervalActualBinding(h0.Start, h0.End, new UnitPrice(ExactDecimal.Parse("5"), UsdPerMwh), h0.Start.AddHours(-12), batchId, 1),
            new IsoFtrIntervalActualBinding(h0.Start, h0.End, new UnitPrice(ExactDecimal.Parse("6"), UsdPerMwh), h0.Start.AddHours(-10), batchId, 2));
        var dupNodeCurve = MakeCurveRequest("pjm_dup_n", from, to, Guid.Parse("75600000-0000-0000-0000-000000000001"));
        var dupPathCurve = MakeCurveRequest("pjm_dup_p", from, to, Guid.Parse("75600000-0000-0000-0000-000000000002"));
        var dupNodeSide = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "on_peak", grid, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(from, to, pay, dupNodeCurve)], NeutralCalendars, new IsoFtrNodeMarketBinding(dupActuals, []));
        var dupPathSide = new IsoPathCongestionSide(Guid.NewGuid(), pjm, NodeA, NodeB, "on_peak", grid, EptClock,
            IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, pay, dupPathCurve)], NeutralCalendars,
            new IsoFtrPathMarketBinding(dupActuals, ImmutableArray<IsoFtrIntervalActualBinding>.Empty));
        var (dupBuild, _) = BuildCurveMarket(h0.End, [
            (dupNodeCurve, from, to, ExactDecimal.Parse("5")),
            (dupPathCurve, from, to, ExactDecimal.Parse("5")),
        ]);
        var dupCtx = new SideValuationContext(dupBuild, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        ExpectError("iso_ftr_actual", () => _ = dupNodeSide.DependenciesAt(dupBuild.Snapshot));
        ExpectError("iso_ftr_actual", () => _ = dupNodeSide.PV(dupCtx));
        ExpectError("iso_ftr_actual", () => _ = dupPathSide.DependenciesAt(dupBuild.Snapshot));
        ExpectError("iso_ftr_actual", () => _ = dupPathSide.PV(dupCtx));

        // 5. SecondaryBilateral billing schedule refused on PrimaryAuction and ArrSelfScheduleZeroCost
        var secAcqZero = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.SecondaryBilateral,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var cleanSrc = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "on_peak", grid, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, pay, dupNodeCurve)], NeutralCalendars);
        var cleanSink = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeB, "on_peak", grid, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, pay, dupNodeCurve)], NeutralCalendars);
        var secBillInst = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), cleanSink, cleanSrc, secAcqZero);
        ExpectError("iso_ftr_billing_schedule", () => secBillInst.ValidateTradeTerms(ExactDecimal.Parse("5"), IsoFtrAcquisitionKind.PrimaryAuction, null, null));
        ExpectError("iso_ftr_billing_schedule", () => secBillInst.ValidateTradeTerms(ExactDecimal.Parse("5"), IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost, null, null));
        secBillInst.ValidateTradeTerms(ExactDecimal.Parse("-5"), IsoFtrAcquisitionKind.SecondaryTransfer, IsoFtrEntitlementSettlementBasis.GrossTargetAllocation, null);

        // 6. Asymmetric sink vs source settled hours conservatively reports SettledHours = min(sink, source)
        // Value before h0 ends (not past-due) with 1 actual supplied on sink only, 0 on source -> sink settled=1, source settled=0 -> overall settled=0!
        var beforeStart = h0.Start.AddHours(-2);
        var sinkOneActual = ImmutableArray.Create(
            new IsoFtrIntervalActualBinding(h0.Start, h0.End, new UnitPrice(ExactDecimal.Parse("10"), UsdPerMwh), beforeStart.AddHours(-1), batchId, 1));
        var asymSink = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeB, "on_peak", grid, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(from, to, pay, dupNodeCurve)], NeutralCalendars, new IsoFtrNodeMarketBinding(sinkOneActual, []));
        var asymSrc = new IsoNodeCongestionSide(Guid.NewGuid(), pjm, NodeA, "on_peak", grid, EptClock,
            IsoFtrValuationPolicy.NodalCongestionCurve, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(from, to, pay, dupNodeCurve)], NeutralCalendars, new IsoFtrNodeMarketBinding([], []));
        var asymAcq = new IsoFtrAcquisitionSide(Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment,
            IsoPriceUnitBasis.PerMwPeriod, new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw), [new(from, to, pay, ExactRatio.One)], NeutralCalendars);
        var asymInst = IsoTransmissionRightInstrument.CreateNodal(Guid.NewGuid(), asymSink, asymSrc, asymAcq);
        var (asymBuild, _) = BuildCurveMarket(beforeStart, [(dupNodeCurve, from, to, ExactDecimal.Parse("5"))]);
        var asymBreak = asymInst.EvaluateBreakdown(new SideValuationContext(asymBuild, new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted)));
        if (asymBreak.SettledHours != 0 || asymBreak.UnsettledHours != hours.Length)
            throw new Exception($"Expected conservative asymmetric settled=0 / unsettled={hours.Length}, got {asymBreak.SettledHours}/{asymBreak.UnsettledHours}");
    }

    private static IsoMarketContract PjmContract() => new(
        RefRev, "pjm", "PJM Interconnection", PjmClockKey, Usd, Mwh, Mw, NercCalKey,
        60, 5, null, IsoVirtualRtBasis.HourlyIntegratedRtLmp, IsoLmpStructure.EnergyCongestionLoss,
        1, IsoFtrSettlementMeasure.CongestionComponent, true, IsoFtrBillingStyle.ProRataMonthly,
        IsoCapacityMarketKind.Rpm, ExactDecimal.Parse("0.01"));

    private static IsoMarketContract ErcotContract() => new(
        RefRev, "ercot", "ERCOT", ErcotClockKey, Usd, Mwh, Mw, NercCalKey,
        60, 15, null, IsoVirtualRtBasis.HourlyMean15mSpp, IsoLmpStructure.SingleSpp,
        1, IsoFtrSettlementMeasure.SettlementPointPrice, true, IsoFtrBillingStyle.UpfrontInvoice,
        IsoCapacityMarketKind.NotApplicable, ExactDecimal.Parse("0.01"));

    private static IsoMarketContract NyisoContract() => new(
        RefRev, "nyiso", "NYISO", PjmClockKey, Usd, Mwh, Mw, NercCalKey,
        60, 5, null, IsoVirtualRtBasis.HourlyIntegratedRtLmp, IsoLmpStructure.EnergyCongestionLoss,
        -1, IsoFtrSettlementMeasure.CongestionComponent, false, IsoFtrBillingStyle.UpfrontOrMultiYear,
        IsoCapacityMarketKind.Icap, ExactDecimal.Parse("0.01"));

    private static CurveRequest MakeCurveRequest(string curveCode, DateOnly from, DateOnly to, Guid contractId) =>
        new(new CurveKey(DefRev, curveCode), new ContractKey(DefRev, contractId));

    private static MarketSnapshot EmptySnapshot(DateTimeOffset valuationAt, DateTimeOffset? knownAt = null)
    {
        var k = knownAt ?? valuationAt;
        return new MarketSnapshot(Guid.NewGuid(), DefRev, valuationAt, k,
            InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [])
            .WithKnowledge(Guid.NewGuid(), k);
    }

    private static (CurveBuild Build, CurveModel Model) BuildCurveMarket(
        DateTimeOffset valuationAt,
        IReadOnlyList<(CurveRequest Request, DateOnly From, DateOnly To, ExactDecimal Price)> quotes)
    {
        var powerCommodity = new ReferenceKey(RefRev, "power");
        var energyBasis = new ReferenceKey(RefRev, "energy_basis");
        var powerBasis = new ReferenceKey(RefRev, "power_basis");
        var mwhUnit = new ReferenceKey(RefRev, "mwh_unit");
        var mwUnit = new ReferenceKey(RefRev, "mw_unit");
        var energyDim = new ReferenceKey(RefRev, "energy");
        var powerDim = new ReferenceKey(RefRev, "power");
        var hubLoc = new ReferenceKey(RefRev, "iso_hub");
        var uniformProfile = new ReferenceKey(RefRev, "uniform");
        var sourceKey = new ReferenceKey(RefRev, "iso_mark");
        var isoIndex = new ReferenceKey(RefRev, "iso_index");

        QuantitySpecification[] quantities =
        [
            new(Mwh, powerCommodity, energyBasis, mwhUnit, energyDim),
            new(Mw, powerCommodity, powerBasis, mwUnit, powerDim),
        ];
        var quoteSpec = new QuoteSpecification(new ReferenceKey(RefRev, "iso_mwh"), QuoteKind.Outright, Usd, Mwh,
            ExactDecimal.Parse("1"), ExactDecimal.Parse("0.0001"), ExactDecimal.Parse("0.0001"),
            ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));

        var contracts = ImmutableArray.CreateBuilder<MarketContract>(quotes.Count);
        var curves = ImmutableArray.CreateBuilder<Curve>(quotes.Count);
        var series = ImmutableArray.CreateBuilder<MarketSeries>(quotes.Count);
        var observations = ImmutableArray.CreateBuilder<SelectedObservation>(quotes.Count);

        for (var i = 0; i < quotes.Count; i++)
        {
            var (req, from, to, price) = quotes[i];
            var seriesKey = new SeriesKey(DefRev, Guid.Parse($"75900000-0000-0000-0000-{i + 1:D12}"));
            var contract = new MarketContract(req.Contract, ContractKind.Forward, from, to,
                new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)), null);
            contracts.Add(contract);
            curves.Add(new Curve(req.Curve, quoteSpec.Key, hubLoc, uniformProfile,
                new SettlementTarget(SettlementKind.Index, isoIndex, null), CurveRule.Direct,
                [req.Contract], [], ObservationRole.TraderMark, sourceKey, null));
            series.Add(new MarketSeries(seriesKey, req.Contract, quoteSpec.Key, null));
            var obsKey = new ObservationKey(DefRev.CatalogId, Guid.NewGuid());
            observations.Add(new SelectedObservation(
                new InputKey(seriesKey, InputUse.Variable),
                new MarketObservation(obsKey, seriesKey, sourceKey, ObservationRole.TraderMark, PublicationState.Final, valuationAt, price)));
        }

        var model = new CurveModel(DefRev, RefRev, quantities, [quoteSpec], contracts.ToImmutable(),
            curves.ToImmutable(), [], [], series.ToImmutable());
        var snapshot = new MarketSnapshot(Guid.NewGuid(), DefRev, valuationAt, valuationAt,
            InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, observations.ToImmutable())
            .WithKnowledge(Guid.NewGuid(), valuationAt);
        var build = model.Build(snapshot, [..quotes.Select(q => q.Request)]);
        return (build, model);
    }

    private static void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{label}: expected '{expected}', got '{actual}'.");
    }

    private static void ExpectError(string code, Action action)
    {
        try
        {
            action();
        }
        catch (MarketDataException ex) when (ex.Code == code)
        {
            return;
        }
        catch (MarketDataException ex)
        {
            throw new Exception($"Expected error code '{code}', got '{ex.Code}': {ex.Message}");
        }
        throw new Exception($"Expected MarketDataException('{code}') but call succeeded.");
    }
}
