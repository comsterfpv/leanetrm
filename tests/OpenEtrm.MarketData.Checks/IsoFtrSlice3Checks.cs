using System.Collections.Immutable;
using System.Globalization;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Iso;
using OpenEtrm.MarketData.Iso.Ftr;
using OpenEtrm.MarketData.Margin;
using OpenEtrm.MarketData.Options;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

internal static class IsoFtrSlice3Checks
{
    private static readonly Guid CatalogId = Guid.Parse("81000000-0000-0000-0000-000000000001");
    private static readonly Guid RefRevisionId = Guid.Parse("81000000-0000-0000-0000-000000000002");
    private static readonly Guid DefRevisionId = Guid.Parse("81000000-0000-0000-0000-000000000003");
    private static readonly ReferenceRevision RefRev = new(CatalogId, RefRevisionId);
    private static readonly DefinitionRevision DefRev = new(CatalogId, DefRevisionId);

    private static readonly ReferenceKey Usd = new(RefRev, "usd");
    private static readonly ReferenceKey Mwh = new(RefRev, "mwh");
    private static readonly ReferenceKey Mw = new(RefRev, "mw");
    private static readonly ReferenceKey EptKey = new(RefRev, "ept");
    private static readonly ReferenceKey CptKey = new(RefRev, "cpt");
    private static readonly ReferenceKey NercCalKey = new(RefRev, "nerc");

    private static readonly PriceUnit UsdPerMwh = new(Usd, Mwh, ExactDecimal.Parse("1"));
    private static readonly PriceUnit UsdPerMw = new(Usd, Mw, ExactDecimal.Parse("1"));

    private static readonly Guid NodeA = Guid.Parse("81000000-0000-0000-0000-000000000011");
    private static readonly Guid NodeB = Guid.Parse("81000000-0000-0000-0000-000000000012");
    private static readonly Guid NodeRn = Guid.Parse("81000000-0000-0000-0000-000000000013");
    private static readonly Guid AuctionId = Guid.Parse("82000000-0000-0000-0000-000000000001");
    private static readonly string ShaA = new('a', 64);

    private static readonly PowerClock EptClock = PowerClock.Capture(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
    private static readonly PowerClock CptClock = PowerClock.Capture(TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"));
    private static readonly SideCalendarPolicy NeutralCalendars = new(
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        SideCalendarPolicy.Implementation);

    private static IsoMarketContract MakeMarket(
        string code, string name, int sign, bool supportsOptions, IsoFtrSettlementMeasure measure, ReferenceKey clockKey) =>
        new(
            RefRev, code, name, clockKey, Usd, Mwh, Mw, NercCalKey,
            60, measure == IsoFtrSettlementMeasure.SettlementPointPrice ? 15 : 5, null,
            measure == IsoFtrSettlementMeasure.SettlementPointPrice ? IsoVirtualRtBasis.HourlyMean15mSpp : IsoVirtualRtBasis.HourlyIntegratedRtLmp,
            measure == IsoFtrSettlementMeasure.SettlementPointPrice ? IsoLmpStructure.SingleSpp : IsoLmpStructure.EnergyCongestionLoss,
            sign, measure, supportsOptions,
            code == "ercot" ? IsoFtrBillingStyle.UpfrontInvoice : IsoFtrBillingStyle.ProRataMonthly,
            code == "ercot" ? IsoCapacityMarketKind.NotApplicable : IsoCapacityMarketKind.Rpm,
            ExactDecimal.Parse("0.01"));

    private static IsoFtrTouGridTerm Grid24(PowerClock clock) =>
        IsoFtrTouGridTerm.From(clock, IsoMarketContract.BuildTouMask("all_hours", 60, 0, 24, true), []);

    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture);

    private static CurveRequest MakeCurveRequest(string curveCode, Guid contractId) =>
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
            var seriesKey = new SeriesKey(DefRev, Guid.Parse($"85900000-0000-0000-0000-{i + 1:D12}"));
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

    public static void InspectSchedules(Action<SidedInstrument, SideValuationContext> inspect)
    {
        var pjm = MakeMarket("pjm", "PJM", +1, true, IsoFtrSettlementMeasure.CongestionComponent, EptKey);
        var grid = Grid24(EptClock);
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 7, 3);
        var payAt = Utc("2026-07-10T00:00:00Z");
        var valAt = Utc("2026-06-01T00:00:00Z");
        var knownAt = Utc("2026-06-01T00:00:00Z");

        var auction = new IsoAuctionDefinition(
            AuctionId, "pjm", IsoAuctionKind.Monthly, "PJM-2026-07", 1, from, to, knownAt, "cleared");
        var optMark = new IsoAuctionClearingPrice(
            Guid.NewGuid(), AuctionId, "24H", IsoRightType.Option, null, NodeA, NodeB,
            ExactDecimal.Parse("2.5"), IsoPriceUnitBasis.PerMwHour, Usd, "SyntheticFixture", ShaA);
        var mtaMark = IsoFtrOptionMtaMark.Create(pjm, optMark, auction, EptClock, grid.ToTimeOfUse(), [], UsdPerMwh);
        var optBinding = new IsoFtrOptionMarketBinding([], [], [new(from, to, mtaMark)], []);

        var optSide = new IsoPathCongestionOptionSide(
            Guid.NewGuid(), pjm, NodeA, NodeB, null, "24H", grid, EptClock,
            IsoFtrOptionValuationPolicy.MarkToAuctionOption,
            IsoFtrOptionSettlementPolicy.StandardDaSpreadOption,
            null, IsoFtrActualRuleTerm.IntervalEndDue,
            [new IsoOptionPeriodTerm(from, to, payAt)],
            NeutralCalendars, optBinding);
        var acq = new IsoFtrAcquisitionSide(
            Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice,
            IsoPriceUnitBasis.PerMwHour, new UnitPrice(ExactDecimal.Parse("48"), UsdPerMw),
            [new(from, to, payAt, ExactRatio.One)], NeutralCalendars);
        var optInst = IsoTransmissionRightInstrument.CreateOption(Guid.NewGuid(), optSide, acq);

        var srcMark = new IsoAuctionClearingPrice(
            Guid.NewGuid(), AuctionId, "24H", IsoRightType.Obligation, NodeA, null, null,
            ExactDecimal.Parse("1.0"), IsoPriceUnitBasis.PerMwHour, Usd, "SyntheticFixture", ShaA);
        var sinkMark = new IsoAuctionClearingPrice(
            Guid.NewGuid(), AuctionId, "24H", IsoRightType.Obligation, NodeB, null, null,
            ExactDecimal.Parse("4.0"), IsoPriceUnitBasis.PerMwHour, Usd, "SyntheticFixture", ShaA);
        var arrBinding = IsoArrClearingBinding.FromNodalAuctionMarks(
            pjm, auction, srcMark, sinkMark, EptClock, grid.ToTimeOfUse(), [], UsdPerMwh, knownAt);
        var arrSide = new IsoArrSide(
            Guid.NewGuid(), pjm, NodeA, NodeB, "24H", grid, EptClock, "stage_1a", AuctionId,
            [new IsoArrPeriodTerm(from, to, payAt)], NeutralCalendars, arrBinding);
        var arrInst = new IsoArrInstrument(Guid.NewGuid(), arrSide);

        var ctx = new SideValuationContext(
            EmptySnapshot(valAt, knownAt),
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        inspect(optInst, ctx);
        inspect(arrInst, ctx);
    }

    public static int Run()
    {
        CheckBachelierNumericalQuadratureAndGreeks();
        CheckErcotOptionAdmissionAndDeratingOracles();
        CheckOptionMtaUnitBasisOracles();
        CheckOptionDirectionVsSignAndGenericRisk();
        CheckMarketRuleOptionRefusals();
        CheckArrValuationAndConversionConservation();
        CheckBidReconciliationAndIsoCreditMethodologies();
        Console.WriteLine("PASS ISO FTR Slice 3: Bachelier quadrature/Greeks, ERCOT §7.9.1.2 derating, option MTA bases, direction/sign & RiskEngine Gamma, NYISO/ISO-NE/SPP refusals, ARR conservation, bid reconciliation, and PJM/ERCOT credit verified");
        return 1;
    }

    private static void CheckBachelierNumericalQuadratureAndGreeks()
    {
        // Independent composite Simpson's rule oracle over smooth positive domain [max(-12, -S/nu), 12]
        static double QuadratureCall(double s, double nu)
        {
            const int n = 4000; // even
            var lo = Math.Max(-12.0, -s / nu);
            const double hi = 12.0;
            if (lo >= hi) return 0.0;
            var h = (hi - lo) / n;
            var invSqrt2Pi = 1.0 / Math.Sqrt(2.0 * Math.PI);
            double F(double z) => (s + nu * z) * invSqrt2Pi * Math.Exp(-0.5 * z * z);
            double sum = F(lo) + F(hi);
            for (var i = 1; i < n; i++)
                sum += (i % 2 == 0 ? 2.0 : 4.0) * F(lo + i * h);
            return sum * h / 3.0;
        }

        var sigma = LatticeDecimal.Parse("10");
        var years = LatticeDecimal.Parse("0.25"); // nu = 10 * 0.5 = 5
        var df = LatticeDecimal.Parse("1");

        foreach (var spreadStr in new[] { "-50", "-5", "0", "5", "50" })
        {
            var s = LatticeDecimal.Parse(spreadStr);
            var inputs = BachelierSpreadCallInputs.FromPathSpreadVol(s, sigma, years, df);
            var res = BachelierSpreadCall.Evaluate(inputs);
            var price = double.Parse(res.UnitPrice.ToExact().ToString(), CultureInfo.InvariantCulture);

            if (res.UnitPrice.CompareTo(LatticeDecimal.Parse("0")) < 0)
                throw new Exception($"Bachelier call went negative at S={spreadStr}: {res.UnitPrice}");

            if (spreadStr == "-50")
            {
                // Deep OTM (d = -10): exact value ~ 3.737e-24; LatticeDecimal 30-digit result is strictly positive!
                if (res.UnitPrice.CompareTo(LatticeDecimal.Parse("0")) <= 0)
                    throw new Exception($"Deep-OTM d=-10 call must remain strictly positive at 30 digits; got {res.UnitPrice}");
            }
            else
            {
                var oracle = QuadratureCall(double.Parse(spreadStr, CultureInfo.InvariantCulture), 5.0);
                if (Math.Abs(price - oracle) > 1e-10)
                    throw new Exception($"Bachelier quadrature mismatch at S={spreadStr}: got {price}, oracle {oracle}");
            }

            if (spreadStr is "-5" or "0" or "5")
            {
                var hs = LatticeDecimal.Parse("0.0001");
                var hv = LatticeDecimal.Parse("0.0001");
                var pUp = BachelierSpreadCall.UnitPrice(BachelierSpreadCallInputs.FromPathSpreadVol(s + hs, sigma, years, df));
                var pDn = BachelierSpreadCall.UnitPrice(BachelierSpreadCallInputs.FromPathSpreadVol(s - hs, sigma, years, df));
                var fdDelta = double.Parse(((pUp - pDn) / (hs + hs)).ToExact().ToString(), CultureInfo.InvariantCulture);
                var fdGamma = double.Parse(((pUp - res.UnitPrice - res.UnitPrice + pDn) / (hs * hs)).ToExact().ToString(), CultureInfo.InvariantCulture);
                var vUp = BachelierSpreadCall.UnitPrice(BachelierSpreadCallInputs.FromPathSpreadVol(s, sigma + hv, years, df));
                var vDn = BachelierSpreadCall.UnitPrice(BachelierSpreadCallInputs.FromPathSpreadVol(s, sigma - hv, years, df));
                var fdVega = double.Parse(((vUp - vDn) / (hv + hv)).ToExact().ToString(), CultureInfo.InvariantCulture);

                var anDelta = double.Parse(res.Delta.ToExact().ToString(), CultureInfo.InvariantCulture);
                var anGamma = double.Parse(res.Gamma.ToExact().ToString(), CultureInfo.InvariantCulture);
                var anVega = double.Parse(res.Vega.ToExact().ToString(), CultureInfo.InvariantCulture);

                if (Math.Abs(fdDelta - anDelta) > 1e-6)
                    throw new Exception($"Bachelier Delta mismatch at S={spreadStr}: an={anDelta}, fd={fdDelta}");
                if (Math.Abs(fdGamma - anGamma) > 1e-5)
                    throw new Exception($"Bachelier Gamma mismatch at S={spreadStr}: an={anGamma}, fd={fdGamma}");
                if (Math.Abs(fdVega - anVega) > 1e-6)
                    throw new Exception($"Bachelier Vega mismatch at S={spreadStr}: an={anVega}, fd={fdVega}");
            }
        }

        // Exact convergence to max(0, S) as nu -> 0+
        foreach (var spreadStr in new[] { "-15", "0", "15" })
        {
            var s = LatticeDecimal.Parse(spreadStr);
            var zeroVol = BachelierSpreadCall.UnitPrice(BachelierSpreadCallInputs.FromPathSpreadVol(s, LatticeDecimal.Parse("0"), years, df));
            var tinyVol = BachelierSpreadCall.UnitPrice(BachelierSpreadCallInputs.FromPathSpreadVol(s, LatticeDecimal.Parse("0.000001"), years, df));
            var intrinsic = LatticeDecimal.Max(s, LatticeDecimal.Parse("0"));
            if (zeroVol != intrinsic)
                throw new Exception($"Zero-vol Bachelier must equal exact intrinsic at S={spreadStr}.");
            if (Math.Abs(double.Parse((tinyVol - intrinsic).ToExact().ToString(), CultureInfo.InvariantCulture)) > 1e-5)
                throw new Exception($"Bachelier must converge to max(0, S) as nu -> 0+ at S={spreadStr}.");
        }

        // Ultra-small totalStdDev tail check (must return exact intrinsic / zero without LatticeDecimal 10^24 overflow)
        var ultraSmallVol = LatticeDecimal.Parse("0.00000000000000000000000001"); // 1e-26
        var deepItmEval = BachelierSpreadCall.Evaluate(BachelierSpreadCallInputs.FromPathSpreadVol(LatticeDecimal.Parse("10"), ultraSmallVol, years, df));
        var deepOtmEval = BachelierSpreadCall.Evaluate(BachelierSpreadCallInputs.FromPathSpreadVol(LatticeDecimal.Parse("-10"), ultraSmallVol, years, df));
        if (deepItmEval.UnitPrice != LatticeDecimal.Parse("10") || deepItmEval.Delta != df || deepItmEval.Gamma != LatticeDecimal.Parse("0") ||
            deepOtmEval.UnitPrice != LatticeDecimal.Parse("0") || deepOtmEval.Delta != LatticeDecimal.Parse("0") || deepOtmEval.Gamma != LatticeDecimal.Parse("0"))
            throw new Exception("Bachelier ultra-small totalStdDev tail evaluation failed.");

        // Correlated nodal vol formula checks (rho = +1, -1, 0.5)
        var corrOne = BachelierSpreadCallInputs.FromNodalVols(
            LatticeDecimal.Parse("7"), LatticeDecimal.Parse("8"), LatticeDecimal.Parse("8"),
            LatticeDecimal.Parse("1"), years, df);
        if (corrOne.SpreadNormalVolatility != LatticeDecimal.Parse("0"))
            throw new Exception($"Equal nodal vols at rho=+1 must produce zero spread vol, got {corrOne.SpreadNormalVolatility}");
        var corrNegOne = BachelierSpreadCallInputs.FromNodalVols(
            LatticeDecimal.Parse("7"), LatticeDecimal.Parse("6"), LatticeDecimal.Parse("4"),
            LatticeDecimal.Parse("-1"), years, df);
        if (corrNegOne.SpreadNormalVolatility != LatticeDecimal.Parse("10"))
            throw new Exception($"Nodal vols (6, 4) at rho=-1 must produce spread vol 10, got {corrNegOne.SpreadNormalVolatility}");
        var corrHalf = BachelierSpreadCallInputs.FromNodalVols(
            LatticeDecimal.Parse("7"), LatticeDecimal.Parse("6"), LatticeDecimal.Parse("6"),
            LatticeDecimal.Parse("0.5"), years, df);
        if (corrHalf.SpreadNormalVolatility != LatticeDecimal.Parse("6"))
            throw new Exception($"Nodal vols (6, 6) at rho=0.5 must produce spread vol 6, got {corrHalf.SpreadNormalVolatility}");
    }

    private static void CheckErcotOptionAdmissionAndDeratingOracles()
    {
        var ercot = MakeMarket("ercot", "ERCOT", +1, true, IsoFtrSettlementMeasure.SettlementPointPrice, CptKey);
        var grid = Grid24(CptClock);
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 7, 2);
        var payAt = Utc("2026-07-10T00:00:00Z");

        // 1. Refuse ERCOT Resource-Node option under ercot_crr_option_hub_lz_v1
        foreach (var rnType in new[] { "RN", "PCCRN", "LCCRN", "PUN" })
        {
            Reject("ercot_resource_node_option_derating_unsupported", () =>
                _ = new IsoPathCongestionOptionSide(
                    Guid.NewGuid(), ercot, NodeA, NodeRn, rnType, "24H", grid, CptClock,
                    IsoFtrOptionValuationPolicy.MarkToAuctionOption,
                    IsoFtrOptionSettlementPolicy.ErcotCrrOptionHubLz,
                    null, IsoFtrActualRuleTerm.IntervalEndDue,
                    [new IsoOptionPeriodTerm(from, to, payAt)], NeutralCalendars));
        }

        // 2. Refuse ERCOT PTP Option with Refund
        Reject("ercot_ptp_option_with_refund_unsupported", () => IsoFtrWire.ParseRightKind("option_with_refund"));
        Reject("ercot_ptp_option_with_refund_unsupported", () => IsoFtrWire.ParseOptionSettlementPolicy("ercot_ptp_option_with_refund_v1"));

        // 3. Direct §7.9.1.2 formula oracles: Target = 100, Derating = 30
        var target = ExactMoney.Parse("100", Usd);
        var derating = ExactMoney.Parse("30", Usd);
        var r80 = IsoErcotRnOptionSettlement.CalculateHour(target, derating, ExactMoney.Parse("80", Usd));
        if (r80.HolderReceipt != ExactMoney.Parse("80", Usd) || r80.DeratingAdjustment != ExactMoney.Parse("-20", Usd))
            throw new Exception($"§7.9.1.2 HedgeValue=80 oracle failed: receipt={r80.HolderReceipt}, adj={r80.DeratingAdjustment}");

        var r50 = IsoErcotRnOptionSettlement.CalculateHour(target, derating, ExactMoney.Parse("50", Usd));
        if (r50.HolderReceipt != ExactMoney.Parse("70", Usd) || r50.DeratingAdjustment != ExactMoney.Parse("-30", Usd))
            throw new Exception($"§7.9.1.2 HedgeValue=50 oracle failed: receipt={r50.HolderReceipt}, adj={r50.DeratingAdjustment}");

        var r120 = IsoErcotRnOptionSettlement.CalculateHour(target, derating, ExactMoney.Parse("120", Usd));
        if (r120.HolderReceipt != ExactMoney.Parse("100", Usd) || r120.DeratingAdjustment != ExactMoney.Parse("0", Usd))
            throw new Exception($"§7.9.1.2 HedgeValue=120 oracle failed: receipt={r120.HolderReceipt}, adj={r120.DeratingAdjustment}");

        // 4. Hub/LZ ERCOT PTP Option succeeds and settles ended DA hours as max(0, sink - source)
        var hours = grid.CompileHours(from, to, CptClock); // 24 hours
        var knownAt = Utc("2026-07-03T00:00:00Z");
        var batchId = Guid.NewGuid();
        var srcActuals = ImmutableArray.CreateBuilder<IsoFtrIntervalActualBinding>(hours.Length);
        var sinkActuals = ImmutableArray.CreateBuilder<IsoFtrIntervalActualBinding>(hours.Length);
        var dets = ImmutableArray.CreateBuilder<IsoOptionHourBillingDeterminant>();
        for (var i = 0; i < hours.Length; i++)
        {
            var h = hours[i];
            var srcPx = i == 0 ? "20" : i == 1 ? "50" : "30";
            var sinkPx = i == 0 ? "120" : i == 1 ? "10" : "30";
            srcActuals.Add(new(h.Start, h.End, new UnitPrice(ExactDecimal.Parse(srcPx), UsdPerMwh), knownAt, batchId, 1));
            sinkActuals.Add(new(h.Start, h.End, new UnitPrice(ExactDecimal.Parse(sinkPx), UsdPerMwh), knownAt, batchId, 1));
            if (i == 0)
                dets.Add(new(Guid.NewGuid(), h.Start, ExactMoney.Parse("30", Usd), ExactMoney.Parse("80", Usd), knownAt));
        }

        var ctx = new SideValuationContext(
            EmptySnapshot(knownAt, knownAt),
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));

        var hubOption = new IsoPathCongestionOptionSide(
            Guid.NewGuid(), ercot, NodeA, NodeB, "HU", "24H", grid, CptClock,
            IsoFtrOptionValuationPolicy.MarkToAuctionOption,
            IsoFtrOptionSettlementPolicy.ErcotCrrOptionHubLz,
            null, IsoFtrActualRuleTerm.IntervalEndDue,
            [new IsoOptionPeriodTerm(from, to, payAt)], NeutralCalendars,
            new IsoFtrOptionMarketBinding(srcActuals.ToImmutable(), sinkActuals.ToImmutable(), [], []));
        var hubVal = (IsoOptionSideValuation)hubOption.PV(ctx);
        if (hubVal.PresentValue != ExactMoney.Parse("100", Usd) || hubVal.SettledHours != 24 || hubVal.UnsettledHours != 0)
            throw new Exception($"ERCOT Hub option settled PV mismatch: got {hubVal.PresentValue}, settled={hubVal.SettledHours}");

        // 5. Resource-Node option under ercot_rn_ptp_option_derated_v1 with certified determinant => 80 (adj -20)
        var rnOption = new IsoPathCongestionOptionSide(
            Guid.NewGuid(), ercot, NodeA, NodeRn, "RN", "24H", grid, CptClock,
            IsoFtrOptionValuationPolicy.MarkToAuctionOption,
            IsoFtrOptionSettlementPolicy.ErcotRnPtpOptionDerated,
            null, IsoFtrActualRuleTerm.IntervalEndDue,
            [new IsoOptionPeriodTerm(from, to, payAt)], NeutralCalendars,
            new IsoFtrOptionMarketBinding(srcActuals.ToImmutable(), sinkActuals.ToImmutable(), [], dets.ToImmutable()));
        var rnVal = (IsoOptionSideValuation)rnOption.PV(ctx);
        if (rnVal.PresentValue != ExactMoney.Parse("80", Usd) || rnVal.TotalDeratingAdjustment != ExactMoney.Parse("-20", Usd))
            throw new Exception($"ERCOT RN derated option PV mismatch: pv={rnVal.PresentValue}, adj={rnVal.TotalDeratingAdjustment}");
        if (rnOption.PricingBindingIdentity is null)
            throw new Exception("ERCOT RN derated option with certified determinants must produce a deterministic PricingBindingIdentity.");
        var rnAcq = new IsoFtrAcquisitionSide(
            Guid.NewGuid(), ercot, IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment, IsoPriceUnitBasis.PerMwHour,
            new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw), [new(from, to, payAt, new ExactRatio(1, 1))], NeutralCalendars, from, to);
        var rnInst = IsoTransmissionRightInstrument.CreateOption(Guid.NewGuid(), rnOption, rnAcq);
        _ = new InstrumentIdentityMap(Guid.NewGuid()).Retain(rnInst);
        // Secondary option must reject IsoFundedPassthrough
        Reject("iso_ftr_settlement_basis", () =>
            rnInst.ValidateTradeTerms(ExactDecimal.Parse("5"), IsoFtrAcquisitionKind.SecondaryTransfer,
                IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough, Guid.NewGuid()));

        // 6. Missing determinant under ercot_rn_ptp_option_derated_v1 => explicit refusal (never silent Target=100!)
        var rnMissing = new IsoPathCongestionOptionSide(
            Guid.NewGuid(), ercot, NodeA, NodeRn, "RN", "24H", grid, CptClock,
            IsoFtrOptionValuationPolicy.MarkToAuctionOption,
            IsoFtrOptionSettlementPolicy.ErcotRnPtpOptionDerated,
            null, IsoFtrActualRuleTerm.IntervalEndDue,
            [new IsoOptionPeriodTerm(from, to, payAt)], NeutralCalendars,
            new IsoFtrOptionMarketBinding(srcActuals.ToImmutable(), sinkActuals.ToImmutable(), [], []));
        Reject("ercot_rn_option_determinants_missing", () => rnMissing.PV(ctx));
    }

    private static void CheckOptionMtaUnitBasisOracles()
    {
        var ercot = MakeMarket("ercot", "ERCOT", +1, true, IsoFtrSettlementMeasure.SettlementPointPrice, CptKey);
        var pjm = MakeMarket("pjm", "PJM", +1, true, IsoFtrSettlementMeasure.CongestionComponent, EptKey);

        // (a) ERCOT per_mw_hour: 2 USD/MW-hr × 100 PeakWD hrs = 200 USD
        var mask20 = TimeOfUse.WeekdayBlock(60, 4, 24, false); // 5 weekdays * 20 hrs = 100 hrs
        var ercotGrid100 = IsoFtrTouGridTerm.From(CptClock, mask20, []);
        var eFrom = new DateOnly(2026, 7, 6);
        var eTo = new DateOnly(2026, 7, 11);
        var ePay = Utc("2026-07-15T00:00:00Z");
        var eValAt = Utc("2026-06-20T00:00:00Z");
        var eAuction = new IsoAuctionDefinition(
            Guid.NewGuid(), "ercot", IsoAuctionKind.Monthly, "ERCOT-2026-07", 1, eFrom, eTo, eValAt, "cleared");
        var eRawMark = new IsoAuctionClearingPrice(
            Guid.NewGuid(), eAuction.Id, "PeakWD", IsoRightType.Option, null, NodeA, NodeB,
            ExactDecimal.Parse("2"), IsoPriceUnitBasis.PerMwHour, Usd, "SyntheticFixture", ShaA);
        var eMta = IsoFtrOptionMtaMark.Create(ercot, eRawMark, eAuction, CptClock, mask20, [], UsdPerMwh);

        var eSide = new IsoPathCongestionOptionSide(
            Guid.NewGuid(), ercot, NodeA, NodeB, "HU", "PeakWD", ercotGrid100, CptClock,
            IsoFtrOptionValuationPolicy.MarkToAuctionOption, IsoFtrOptionSettlementPolicy.ErcotCrrOptionHubLz,
            null, IsoFtrActualRuleTerm.IntervalEndDue, [new(eFrom, eTo, ePay)], NeutralCalendars,
            new IsoFtrOptionMarketBinding([], [], [new(eFrom, eTo, eMta)], []));
        var eCtx = new SideValuationContext(
            EmptySnapshot(eValAt, eValAt),
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var eVal = (IsoOptionSideValuation)eSide.PV(eCtx);
        if (eVal.PresentValue != ExactMoney.Parse("200", Usd) || eVal.UnsettledHours != 100)
            throw new Exception($"ERCOT option MTA per_mw_hour oracle failed: got {eVal.PresentValue} ({eVal.UnsettledHours}h), expected 200 (100h)");

        // (b) PJM per_mw_period: 3,520 USD/MW-month / 352 OnPeak hrs = 10 USD/MW-hr × 160 remaining unsettled hrs = 1,600 USD
        var pjmHolidays = new[] { new DateOnly(2026, 7, 3) };
        var pjmMask = IsoMarketContract.BuildTouMask("on_peak", 60, 7, 23, false);
        var pjmGrid = IsoFtrTouGridTerm.From(EptClock, pjmMask, pjmHolidays);
        var pFrom = new DateOnly(2026, 7, 1);
        var pTo = new DateOnly(2026, 8, 1);
        var pHours = pjmGrid.CompileHours(pFrom, pTo, EptClock);
        if (pHours.Length != 352)
            throw new Exception($"Expected 352 PJM OnPeak hours in July 2026, got {pHours.Length}");

        var midValAt = pHours[191].End; // 192 settled, 160 unsettled!
        var pPay = Utc("2026-08-15T00:00:00Z");
        var pAuction = new IsoAuctionDefinition(
            Guid.NewGuid(), "pjm", IsoAuctionKind.Monthly, "PJM-2026-07", 1, pFrom, pTo, Utc("2026-06-15T00:00:00Z"), "cleared");
        var pRawMark = new IsoAuctionClearingPrice(
            Guid.NewGuid(), pAuction.Id, "OnPeak", IsoRightType.Option, null, NodeA, NodeB,
            ExactDecimal.Parse("3520"), IsoPriceUnitBasis.PerMwPeriod, Usd, "SyntheticFixture", ShaA);
        var pMta = IsoFtrOptionMtaMark.Create(pjm, pRawMark, pAuction, EptClock, pjmMask, pjmHolidays, UsdPerMwh);

        var pSrcAct = ImmutableArray.CreateBuilder<IsoFtrIntervalActualBinding>(192);
        var pSinkAct = ImmutableArray.CreateBuilder<IsoFtrIntervalActualBinding>(192);
        var batchId = Guid.NewGuid();
        for (var i = 0; i < 192; i++)
        {
            var h = pHours[i];
            pSrcAct.Add(new(h.Start, h.End, new UnitPrice(ExactDecimal.Parse("10"), UsdPerMwh), midValAt, batchId, 1));
            pSinkAct.Add(new(h.Start, h.End, new UnitPrice(ExactDecimal.Parse("10"), UsdPerMwh), midValAt, batchId, 1));
        }

        var pSide = new IsoPathCongestionOptionSide(
            Guid.NewGuid(), pjm, NodeA, NodeB, null, "OnPeak", pjmGrid, EptClock,
            IsoFtrOptionValuationPolicy.MarkToAuctionOption, IsoFtrOptionSettlementPolicy.StandardDaSpreadOption,
            null, IsoFtrActualRuleTerm.IntervalEndDue, [new(pFrom, pTo, pPay)], NeutralCalendars,
            new IsoFtrOptionMarketBinding(pSrcAct.ToImmutable(), pSinkAct.ToImmutable(), [new(pFrom, pTo, pMta)], []));
        var pCtx = new SideValuationContext(
            EmptySnapshot(midValAt, midValAt),
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        var pVal = (IsoOptionSideValuation)pSide.PV(pCtx);
        if (pVal.SettledHours != 192 || pVal.UnsettledHours != 160 || pVal.PresentValue != ExactMoney.Parse("1600", Usd))
            throw new Exception($"PJM option MTA per_mw_period oracle failed: pv={pVal.PresentValue}, settled={pVal.SettledHours}, unsettled={pVal.UnsettledHours}");
    }

    private static void CheckOptionDirectionVsSignAndGenericRisk()
    {
        var pjm = MakeMarket("pjm", "PJM", +1, true, IsoFtrSettlementMeasure.CongestionComponent, EptKey);
        var grid = Grid24(EptClock);
        var from = new DateOnly(2026, 9, 1);
        var to = new DateOnly(2026, 9, 2); // 24 hours
        var payAt = Utc("2026-09-15T00:00:00Z");
        var valAt = Utc("2026-06-01T00:00:00Z");

        var cNodeA = MakeCurveRequest("pjm_node_a", Guid.Parse("85000000-0000-0000-0000-000000000001"));
        var cNodeB = MakeCurveRequest("pjm_node_b", Guid.Parse("85000000-0000-0000-0000-000000000002"));
        var (build, model) = BuildCurveMarket(valAt, [
            (cNodeA, from, to, ExactDecimal.Parse("10")),
            (cNodeB, from, to, ExactDecimal.Parse("15")),
        ]);
        var discounting = new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted);

        var acq = new IsoFtrAcquisitionSide(
            Guid.NewGuid(), pjm, IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice,
            IsoPriceUnitBasis.PerMwHour, new UnitPrice(ExactDecimal.Parse("0"), UsdPerMw),
            [new(from, to, payAt, ExactRatio.One)], NeutralCalendars);

        // Forward option A -> B (sink B=15, src A=10 => forward spread +5)
        var optAB = new IsoPathCongestionOptionSide(
            Guid.Parse("83000000-0000-0000-0000-000000000001"), pjm, NodeA, NodeB, null, "24H", grid, EptClock,
            IsoFtrOptionValuationPolicy.BachelierHourlySpreadOption, IsoFtrOptionSettlementPolicy.StandardDaSpreadOption,
            IsoFtrVolatilityInputMode.NodalNormalVolWithCorrelation, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(from, to, payAt, null, cNodeB, cNodeA, null, ExactDecimal.Parse("10"), ExactDecimal.Parse("8"), ExactDecimal.Parse("0.4"))],
            NeutralCalendars);
        var instAB = IsoTransmissionRightInstrument.CreateOption(Guid.Parse("84000000-0000-0000-0000-000000000001"), optAB, acq);

        // Reverse option B -> A (sink A=10, src B=15 => forward spread -5)
        var optBA = new IsoPathCongestionOptionSide(
            Guid.Parse("83000000-0000-0000-0000-000000000002"), pjm, NodeB, NodeA, null, "24H", grid, EptClock,
            IsoFtrOptionValuationPolicy.BachelierHourlySpreadOption, IsoFtrOptionSettlementPolicy.StandardDaSpreadOption,
            IsoFtrVolatilityInputMode.NodalNormalVolWithCorrelation, IsoFtrActualRuleTerm.IntervalEndDue,
            [new(from, to, payAt, null, cNodeA, cNodeB, null, ExactDecimal.Parse("8"), ExactDecimal.Parse("10"), ExactDecimal.Parse("0.4"))],
            NeutralCalendars);
        var instBA = IsoTransmissionRightInstrument.CreateOption(Guid.Parse("84000000-0000-0000-0000-000000000002"), optBA, acq);

        // Direction vs sign validation:
        Reject("iso_ftr_primary_quantity", () => instAB.ValidateTradeTerms(ExactDecimal.Parse("-1"), IsoFtrAcquisitionKind.PrimaryAuction, null, null));
        Reject("iso_ftr_option_arr_unsupported", () => instAB.ValidateTradeTerms(ExactDecimal.Parse("1"), IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost, null, null));
        instBA.ValidateTradeTerms(ExactDecimal.Parse("1"), IsoFtrAcquisitionKind.PrimaryAuction, null, null);
        instAB.ValidateTradeTerms(ExactDecimal.Parse("-1"), IsoFtrAcquisitionKind.SecondaryTransfer, IsoFtrEntitlementSettlementBasis.GrossTargetAllocation, null);

        if (DefinitionIdentity.For(instAB) == DefinitionIdentity.For(instBA))
            throw new Exception("Long reverse option (B -> A) must have a distinct EconomicIdentity from (A -> B).");

        // Compare +1 MW on (B -> A) (positive OTM option value) vs -1 MW secondary short on (A -> B) (negative ITM short value)
        // PLUS D516 cross-book unit reuse: two books holding instAB (+10 MW and +5 MW) share UnitPricerCalls!
        var book1 = Guid.Parse("85000000-0000-0000-0000-000000000011");
        var book2 = Guid.Parse("85000000-0000-0000-0000-000000000012");
        var bookRev = Guid.Parse("85000000-0000-0000-0000-000000000013");
        var bookShort = Guid.Parse("85000000-0000-0000-0000-000000000014");

        var setup = new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, discounting);
        var portfolio = ValuationPortfolio.FromTrades(
        [
            new(Guid.NewGuid(), book1, [new(Guid.NewGuid(), instAB, new(ExactDecimal.Parse("10"), Mw))]),
            new(Guid.NewGuid(), book2, [new(Guid.NewGuid(), instAB, new(ExactDecimal.Parse("5"), Mw))]),
            new(Guid.NewGuid(), bookShort, [new(Guid.NewGuid(), instAB, new(ExactDecimal.Parse("-1"), Mw))]),
            new(Guid.NewGuid(), bookRev, [new(Guid.NewGuid(), instBA, new(ExactDecimal.Parse("1"), Mw))]),
        ], setup);

        var prepared = RiskEngine.Prepare(model, build.Snapshot, [portfolio]);
        var bumps = prepared.Factors
            .Select(fa => new QuoteBump(fa.Input, fa.Quote, fa.Unit, ExactDecimal.Parse("0.5"), QuoteBump.Convention))
            .ToImmutableArray();
        var run = RiskEngine.CalculateExact(prepared, bumps, RiskEngine.ExactNumericalPolicy);

        // 2 unique instruments × 5 scenarios (base + 2*(up, down)) = 10 UnitPricerCalls (4 holdings reuse 2 instruments!)
        if (run.Work.UnitPricerCalls != 10)
            throw new Exception($"Expected 10 UnitPricerCalls (2 unique option instruments × 5 scenarios), got {run.Work.UnitPricerCalls}");

        var baseByBook = run.Groups.Single().BaseValues.ToDictionary(v => v.BookId, v => double.Parse(v.Value.ToMoney().Amount.ToString(), CultureInfo.InvariantCulture));
        if (baseByBook[bookRev] <= 0)
            throw new Exception($"Long reverse option +1 MW on (B->A) must have strictly positive PV, got {baseByBook[bookRev]}");
        if (baseByBook[bookShort] >= 0)
            throw new Exception($"Short secondary option -1 MW on (A->B) must have strictly negative PV, got {baseByBook[bookShort]}");
        if (Math.Abs(baseByBook[book1] - 2.0 * baseByBook[book2]) > 1e-6)
            throw new Exception($"D516 cross-book linear scaling mismatch: book1={baseByBook[book1]}, book2={baseByBook[book2]}");

        // Generic RiskEngine shocks on sink B must produce strictly positive Delta and strictly positive Gamma on long option book1!
        var factorA = prepared.Factors.Single(fa => fa.Contract == cNodeA.Contract);
        var factorB = prepared.Factors.Single(fa => fa.Contract == cNodeB.Contract);
        var sinkFactor = run.Groups.Single().Factors.Single(fa => fa.Bump.Input == factorB.Input).Totals.ToDictionary(t => t.BookId);
        var srcFactor = run.Groups.Single().Factors.Single(fa => fa.Bump.Input == factorA.Input).Totals.ToDictionary(t => t.BookId);
        var sinkDelta = double.Parse(sinkFactor[book1].Values.Delta.Value.ToMoney().Amount.ToString(), CultureInfo.InvariantCulture);
        var sinkGamma = double.Parse(sinkFactor[book1].Values.Gamma.Value.ToMoney().Amount.ToString(), CultureInfo.InvariantCulture);
        var srcDelta = double.Parse(srcFactor[book1].Values.Delta.Value.ToMoney().Amount.ToString(), CultureInfo.InvariantCulture);
        var srcGamma = double.Parse(srcFactor[book1].Values.Gamma.Value.ToMoney().Amount.ToString(), CultureInfo.InvariantCulture);

        if (sinkDelta <= 0 || srcDelta >= 0)
            throw new Exception($"Option generic RiskEngine Delta sign wrong: sinkDelta={sinkDelta}, srcDelta={srcDelta}");
        if (Math.Abs(sinkDelta + srcDelta) > 1e-4)
            throw new Exception($"Option sink/source Delta must be equal and opposite: sinkDelta={sinkDelta}, srcDelta={srcDelta}");
        if (sinkGamma <= 0 || srcGamma <= 0)
            throw new Exception($"Long option must have strictly positive Gamma under generic RiskEngine shocks: sinkGamma={sinkGamma}, srcGamma={srcGamma}");
    }

    private static void CheckMarketRuleOptionRefusals()
    {
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 7, 2);
        var payAt = Utc("2026-07-10T00:00:00Z");

        foreach (var (code, name, sign, clock, clockKey) in new[]
        {
            ("nyiso", "NYISO", -1, EptClock, EptKey),
            ("isone", "ISO-NE", +1, EptClock, EptKey),
            ("spp", "SPP", +1, CptClock, CptKey),
        })
        {
            var mkt = MakeMarket(code, name, sign, supportsOptions: false, IsoFtrSettlementMeasure.CongestionComponent, clockKey);
            Reject("iso_ftr_options_unsupported", () =>
                _ = new IsoPathCongestionOptionSide(
                    Guid.NewGuid(), mkt, NodeA, NodeB, null, "24H", Grid24(clock), clock,
                    IsoFtrOptionValuationPolicy.MarkToAuctionOption, IsoFtrOptionSettlementPolicy.StandardDaSpreadOption,
                    null, IsoFtrActualRuleTerm.IntervalEndDue, [new(from, to, payAt)], NeutralCalendars));
        }
    }

    private static void CheckArrValuationAndConversionConservation()
    {
        var pjm = MakeMarket("pjm", "PJM", +1, true, IsoFtrSettlementMeasure.CongestionComponent, EptKey);
        var grid = Grid24(EptClock);
        var from = new DateOnly(2026, 7, 1);
        var to = new DateOnly(2026, 7, 3); // 48 hours
        var payAt = Utc("2026-07-15T00:00:00Z");
        var clearAt = Utc("2026-06-15T00:00:00Z");
        var auction = new IsoAuctionDefinition(
            AuctionId, "pjm", IsoAuctionKind.Annual, "PJM-ARR-2026", 1, from, to, clearAt, "cleared");

        var srcMark = new IsoAuctionClearingPrice(
            Guid.NewGuid(), AuctionId, "24H", IsoRightType.Obligation, NodeA, null, null,
            ExactDecimal.Parse("48"), IsoPriceUnitBasis.PerMwPeriod, Usd, "SyntheticFixture", ShaA); // 1/MWh
        var sinkMark = new IsoAuctionClearingPrice(
            Guid.NewGuid(), AuctionId, "24H", IsoRightType.Obligation, NodeB, null, null,
            ExactDecimal.Parse("192"), IsoPriceUnitBasis.PerMwPeriod, Usd, "SyntheticFixture", ShaA); // 4/MWh
        var binding = IsoArrClearingBinding.FromNodalAuctionMarks(
            pjm, auction, srcMark, sinkMark, EptClock, grid.ToTimeOfUse(), [], UsdPerMwh, clearAt);

        var arrSide = new IsoArrSide(
            Guid.Parse("86000000-0000-0000-0000-000000000001"), pjm, NodeA, NodeB, "24H", grid, EptClock,
            "stage_1a", AuctionId, [new(from, to, payAt)], NeutralCalendars, binding);
        var arr1 = new IsoArrInstrument(Guid.Parse("87000000-0000-0000-0000-000000000001"), arrSide);
        var arrDup = new IsoArrInstrument(Guid.Parse("87000000-0000-0000-0000-000000000099"), arrSide);

        // D516 Intern/Retain check
        var map = new InstrumentIdentityMap(Guid.NewGuid());
        if (!ReferenceEquals(map.Intern(arr1), arr1) || !ReferenceEquals(map.Intern(arrDup), arr1))
            throw new Exception("Equivalent IsoArrInstrument definitions must intern to one retained instance.");
        Reject("instrument_identity", () => map.Retain(arrDup));

        // Unit PV = (4 - 1) * 48 = 144 USD/MW
        var ctx = new SideValuationContext(
            EmptySnapshot(clearAt, clearAt),
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        if (arr1.PV(ctx).PresentValue != ExactMoney.Parse("144", Usd))
            throw new Exception($"ARR unit PV mismatch: expected 144, got {arr1.PV(ctx).PresentValue}");

        // Historical cutoff before clearing refuses cleanly
        var earlyCtx = new SideValuationContext(
            EmptySnapshot(clearAt.AddDays(-1), clearAt.AddDays(-1)),
            new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted));
        Reject("iso_arr_clearing_missing", () => arr1.PV(earlyCtx));

        // ARR partial self-schedule conversion conservation proof: Allocated = 50 MW -> convert 20 -> convert 30 -> reject +0.01
        var allocId = Guid.NewGuid();
        var alloc = ExactDecimal.Parse("50");
        var c1 = IsoArrConversion.ValidateAndPlan(allocId, alloc, ExactDecimal.Parse("0"), ExactDecimal.Parse("20"));
        if (c1.RemainingCashArrMw != ExactDecimal.Parse("30") || c1.TotalConvertedMw != ExactDecimal.Parse("20") ||
            c1.RemainingCashArrMw + c1.TotalConvertedMw != alloc)
            throw new Exception("ARR conversion step 1 conservation failed.");

        var c2 = IsoArrConversion.ValidateAndPlan(allocId, alloc, c1.TotalConvertedMw, ExactDecimal.Parse("30"));
        if (c2.RemainingCashArrMw != ExactDecimal.Parse("0") || c2.TotalConvertedMw != alloc)
            throw new Exception("ARR conversion step 2 conservation failed.");

        Reject("iso_arr_over_conversion", () => IsoArrConversion.ValidateAndPlan(allocId, alloc, c1.TotalConvertedMw, ExactDecimal.Parse("30.01")));
        Reject("iso_arr_over_conversion", () => IsoArrConversion.ValidateAndPlan(allocId, alloc, c2.TotalConvertedMw, ExactDecimal.Parse("1")));
        Reject("iso_arr_conversion_quantity", () => IsoArrConversion.ValidateAndPlan(allocId, alloc, ExactDecimal.Parse("0"), ExactDecimal.Parse("0")));
    }

    private static void CheckBidReconciliationAndIsoCreditMethodologies()
    {
        var portfolioId = Guid.NewGuid();
        var b1 = Guid.NewGuid();
        var b2 = Guid.NewGuid();
        var b3 = Guid.NewGuid();
        var a1 = Guid.NewGuid();
        var aUnmatched = Guid.NewGuid();

        var rec = IsoAuctionBidReconciler.Reconcile(
            portfolioId, AuctionId,
            [
                new(b1, "BID-1", NodeA, NodeB, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("10"), ExactDecimal.Parse("5.5"), IsoPriceUnitBasis.PerMwHour, ExactDecimal.Parse("1200")),
                new(b2, "BID-2", NodeA, NodeB, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("10"), ExactDecimal.Parse("4.0"), IsoPriceUnitBasis.PerMwHour, ExactDecimal.Parse("800")),
                new(b3, "BID-3", NodeB, NodeA, "OnPeak", IsoFtrRightKind.Option, ExactDecimal.Parse("5"), ExactDecimal.Parse("1.5"), IsoPriceUnitBasis.PerMwHour, ExactDecimal.Parse("500")),
            ],
            [
                new(a1, "AWD-1", NodeA, NodeB, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("14"), ExactDecimal.Parse("3.5"), IsoPriceUnitBasis.PerMwHour),
                new(aUnmatched, "AWD-UNMATCHED", NodeA, NodeRn, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("3"), ExactDecimal.Parse("2.0"), IsoPriceUnitBasis.PerMwHour),
            ],
            creditLimit: ExactDecimal.Parse("4000"));

        if (rec.FullClearedCount != 1 || rec.PartialClearedCount != 1 || rec.RejectedCount != 1 || rec.UnmatchedAwardCount != 1)
            throw new Exception($"Bid reconciliation counts wrong: full={rec.FullClearedCount}, partial={rec.PartialClearedCount}, rej={rec.RejectedCount}, unm={rec.UnmatchedAwardCount}");
        if (rec.TotalBidMw != ExactDecimal.Parse("25") || rec.TotalClearedMw != ExactDecimal.Parse("14") ||
            rec.TotalRejectedMw != ExactDecimal.Parse("11") || rec.TotalUnmatchedAwardMw != ExactDecimal.Parse("3") ||
            rec.CreditHeadroom != ExactDecimal.Parse("1500"))
            throw new Exception("Bid reconciliation MW/credit totals mismatch.");

        var l1 = rec.Lines.Single(l => l.BidId == b1);
        var l2 = rec.Lines.Single(l => l.BidId == b2);
        if (l1.ClearedMw != ExactDecimal.Parse("10") || l1.ClearingMarginPerMw != ExactDecimal.Parse("2") ||
            l2.ClearedMw != ExactDecimal.Parse("4") || l2.RejectedMw != ExactDecimal.Parse("6") || l2.ClearingMarginPerMw != ExactDecimal.Parse("0.5"))
            throw new Exception("Bid merit-order clearing or clearing margin mismatch.");

        // Below-clearing bid must stay Rejected and award must stay UnmatchedAward; duplicate BidId must refuse
        var belowClearing = IsoAuctionBidReconciler.Reconcile(
            portfolioId, AuctionId,
            [new(b1, "BID-LOW", NodeA, NodeB, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("10"), ExactDecimal.Parse("1.0"), IsoPriceUnitBasis.PerMwHour, ExactDecimal.Parse("100"))],
            [new(a1, "AWD-HIGH", NodeA, NodeB, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("10"), ExactDecimal.Parse("3.0"), IsoPriceUnitBasis.PerMwHour)]);
        if (belowClearing.RejectedCount != 1 || belowClearing.UnmatchedAwardCount != 1 || belowClearing.TotalClearedMw != ExactDecimal.Parse("0"))
            throw new Exception("Bid priced below clearing price must never match an award.");
        Reject("iso_bid_reconciliation", () => IsoAuctionBidReconciler.Reconcile(
            portfolioId, AuctionId,
            [
                new(b1, "BID-A", NodeA, NodeB, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("5"), ExactDecimal.Parse("5"), IsoPriceUnitBasis.PerMwHour, ExactDecimal.Parse("10")),
                new(b1, "BID-B", NodeA, NodeB, "OnPeak", IsoFtrRightKind.Obligation, ExactDecimal.Parse("5"), ExactDecimal.Parse("5"), IsoPriceUnitBasis.PerMwHour, ExactDecimal.Parse("10")),
            ],
            []));

        // PJM FTR Credit (pjm_ftr_credit_v1) oracle, additive breakdown, optional collateral & determinism
        var pjmMethod = new PjmFtrCreditMethodology();
        var acctId = Guid.NewGuid();
        IsoFtrCreditPositionInput[] pjmPositions =
        [
            new(Guid.Parse("88000000-0000-0000-0000-000000000001"), "TR-PJM-1", "pjm", acctId, "PJM-ACCT",
                IsoFtrRightKind.Obligation, NodeA, NodeB, "OnPeak", ExactDecimal.Parse("10"), 100,
                ExactDecimal.Parse("-2"), ExactDecimal.Parse("0"), ExactDecimal.Parse("500"), Usd),
            new(Guid.Parse("88000000-0000-0000-0000-000000000002"), "TR-PJM-2", "pjm", acctId, "PJM-ACCT",
                IsoFtrRightKind.Option, NodeA, NodeB, "OnPeak", ExactDecimal.Parse("10"), 100,
                ExactDecimal.Parse("3"), ExactDecimal.Parse("3"), ExactDecimal.Parse("0"), Usd),
        ];
        var pjmParams = new PjmFtrCreditParameters("pjm_tariff_2026_v1", ExactDecimal.Parse("0.10"), ExactDecimal.Parse("0.05"), ExactDecimal.Parse("5000"));
        var pjmRes1 = pjmMethod.Assess(pjmPositions, pjmParams, Usd);
        var pjmRes2 = pjmMethod.Assess(pjmPositions.Reverse().ToArray(), pjmParams, Usd);

        if (pjmRes1.TotalPortfolioCreditRequirement != ExactDecimal.Parse("2200") ||
            pjmRes1.TotalPathExposureComponent + pjmRes1.TotalFloorAndAdderComponent != pjmRes1.TotalPortfolioCreditRequirement ||
            pjmRes1.CreditHeadroom != ExactDecimal.Parse("2800") ||
            pjmRes1.ResultKind != MarginResultKind.InternalEstimate || pjmRes1.IsOfficialIsoCreditCall)
            throw new Exception($"PJM credit oracle mismatch: req={pjmRes1.TotalPortfolioCreditRequirement}, exp={pjmRes1.TotalPathExposureComponent}, flr={pjmRes1.TotalFloorAndAdderComponent}, headroom={pjmRes1.CreditHeadroom}");
        if (pjmRes1.InputSha256 != pjmRes2.InputSha256 || pjmRes1.OutputSha256 != pjmRes2.OutputSha256)
            throw new Exception("PJM credit assessment must be permutation-invariant and deterministic.");
        var pjmNoCol = pjmMethod.Assess(pjmPositions, pjmParams with { PostedCollateral = null }, Usd);
        if (pjmNoCol.PostedCollateral is not null || pjmNoCol.CreditHeadroom is not null)
            throw new Exception("Omitted PostedCollateral must yield null CreditHeadroom (no silent 0 default).");

        // ERCOT CRR Credit (ercot_crr_credit_v1): negative obligation carries buffer; long option carries ZERO negative obligation buffer!
        var ercotMethod = new ErcotCrrCreditMethodology();
        IsoFtrCreditPositionInput[] ercotPositions =
        [
            new(Guid.Parse("88000000-0000-0000-0000-000000000003"), "TR-ERCOT-1", "ercot", acctId, "ERCOT-CRRAH",
                IsoFtrRightKind.Obligation, NodeA, NodeB, "PeakWD", ExactDecimal.Parse("10"), 100,
                ExactDecimal.Parse("-3"), ExactDecimal.Parse("-3"), ExactDecimal.Parse("1000"), Usd),
            new(Guid.Parse("88000000-0000-0000-0000-000000000004"), "TR-ERCOT-2", "ercot", acctId, "ERCOT-CRRAH",
                IsoFtrRightKind.Option, NodeA, NodeB, "PeakWD", ExactDecimal.Parse("10"), 100,
                ExactDecimal.Parse("-3"), ExactDecimal.Parse("0"), ExactDecimal.Parse("200"), Usd),
        ];
        var ercotParams = new ErcotCrrCreditParameters("ercot_nprr_2026_v1", ExactDecimal.Parse("0.5"), ExactDecimal.Parse("1.25"), ExactDecimal.Parse("0.15"), ExactDecimal.Parse("6000"));
        var ercotRes = ercotMethod.Assess(ercotPositions, ercotParams, Usd);
        if (ercotRes.TotalPortfolioCreditRequirement != ExactDecimal.Parse("4400") ||
            ercotRes.TotalPathExposureComponent + ercotRes.TotalNegativeObligationBuffer + ercotRes.TotalFloorAndAdderComponent != ercotRes.TotalPortfolioCreditRequirement ||
            ercotRes.TotalNegativeObligationBuffer != ExactDecimal.Parse("3750") ||
            ercotRes.CreditHeadroom != ExactDecimal.Parse("1600") ||
            ercotRes.ResultKind != MarginResultKind.InternalEstimate)
            throw new Exception($"ERCOT credit oracle mismatch: req={ercotRes.TotalPortfolioCreditRequirement}, negBuf={ercotRes.TotalNegativeObligationBuffer}, headroom={ercotRes.CreditHeadroom}");
        var ercotNoCol = ercotMethod.Assess(ercotPositions, ercotParams with { PostedCollateral = null }, Usd);
        if (ercotNoCol.PostedCollateral is not null || ercotNoCol.CreditHeadroom is not null)
            throw new Exception("Omitted ERCOT PostedCollateral must yield null CreditHeadroom.");

        // Parameter refusals (zero silent defaults)
        Reject("iso_credit_parameters", () => pjmMethod.Assess(pjmPositions, pjmParams with { MinimumPerMwhFloor = ExactDecimal.Parse("-0.01") }, Usd));
        Reject("iso_credit_parameters", () => ercotMethod.Assess(ercotPositions, ercotParams with { NegativeObligationBufferMultiplier = ExactDecimal.Parse("0.9") }, Usd));
    }

    private static void Reject(string expectedCode, Action action)
    {
        try
        {
            action();
        }
        catch (MarketDataException ex) when (ex.Code == expectedCode)
        {
            return;
        }
        catch (MarketDataException ex)
        {
            throw new Exception($"Expected MarketDataException '{expectedCode}', got '{ex.Code}': {ex.Message}");
        }
        throw new Exception($"Expected MarketDataException '{expectedCode}', but succeeded.");
    }
}
