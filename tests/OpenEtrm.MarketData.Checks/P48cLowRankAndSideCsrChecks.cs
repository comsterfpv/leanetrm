using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Calculation;
using OpenEtrm.MarketData.Options;
using OpenEtrm.MarketData.Power.Structured;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

internal static class P48cLowRankAndSideCsrChecks
{
    public static int Run()
    {
        var count = 0;
        void Check(string name, Action body)
        {
            body();
            count++;
            Console.WriteLine($"PASS p48c: {name}");
        }

        Check("side-level CSR indexes shared Sides once and preserves leaf FuturesContract dispatch", CheckSideLevelCsrAndSharedSideReuse);
        Check("qualified intra-hub cancellation skipping skips zero-net-shift spreads with bit-for-bit exact rational parity", CheckIntraHubCancellationSkippingAndParity);
        Check("cancellation skipping safety invariants never skip non-zero net shift, scaled child, asymmetric weight, differing discounts, or options", CheckCancellationSkippingSafetyInvariants);
        Check("cancellation skipping never suppresses curve quote-bounds validation on cancelled spreads", CheckCancellationSkippingPreservesCurveValidation);
        Check("deterministic counter RNG is stateless, order-independent, zero-libm and passes normal moment & CDF checks", CheckDeterministicCounterRng);
        Check("low-rank factor MC enforces explicit opt-in policy, bounds, Kirk domain refusal and cancellation", CheckLowRankPolicyAndValidationRefusals);
        Check("low-rank factor MC lifts 128-factor cap (F=500, K=16) and matches analytical Gaussian VaR/ES & Euler allocation oracle", CheckLowRankLinearAnalyticalOracle);
        Check("low-rank factor MC multi-book B x B Cholesky guarantees exact cross-book idiosyncratic cancellation", CheckLowRankMultiBookIdiosyncraticCancellation);
        Check("low-rank factor MC nonlinear Bachelier & Kirk FTR options match independent brute-force pathwise oracle and shared-pdf bit-identity", CheckLowRankNonlinearFtrOptionsOracle);
        Check("low-rank factor MC is bit-for-bit identical across 1T, 2T, 4T and 8T for K in {16, 32, 64, 100}", CheckLowRankThreadDeterminismAcrossK);
        Check("low-rank factor MC complete-pivoted PSD Cholesky handles multi-scale portfolios and extreme sigma/w scaling without variance loss", CheckMultiScalePivotedCholeskyAndScaling);
        Check("Bachelier SIMD (4/8-lane) and precomputed kernels refuse invalid right, stdDev, strike and discount identically to scalar", CheckBachelierSimdAndPrecomputedValidation);
        Check("qualified cancellation skipping on depth-1 layered base scenario preserves exact GraphWork and rational parity", CheckDepth1LayeredCancellationGraphWorkParity);
        Check("hardening: canonical +0.0 base option PV, dual-fault 8-path lowest-lane exception precedence, and scale-safe StdDev above 1e154", CheckHardeningNormalizationsDualFaultAndScaleSafeStdDev);

        Console.WriteLine($"PASS p48c total: {count} checks passed.");
        return count;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static Guid MakeId(int n, byte tag = 48) => new(n, 0, 0, 0, 0, 0, 0, 0, 0, 0, tag);

    private sealed class SimpleBindingResolver(HashSet<CurveKey> visible) : ICurveBindingResolver
    {
        public CurveKey Resolve(LogicalCurveKey key, ResolvedCalculationContext context) =>
            throw new MarketDataException("curve_binding", "Logical curves are not used in this synthetic test.");
        public void RequireVisible(CurveKey key, ResolvedCalculationContext context)
        {
            if (!visible.Contains(key)) throw new MarketDataException("definition_pin", "Unexpected curve key.");
        }
    }

    private sealed class PerPaymentDateDiscounting(ImmutableDictionary<DateTimeOffset, ExactDecimal> factors) : ISideDiscounting
    {
        public ImmutableArray<SidePaymentFactor> Resolve(ImmutableArray<SidePaymentKey> payments, MarketSnapshot snapshot)
        {
            SideValuationContext.Validate(snapshot, this);
            return [.. payments.Select(p =>
            {
                p.RequireUndue(snapshot);
                if (!factors.TryGetValue(p.PaymentAt, out var df))
                    throw new MarketDataException("side_payment_factors", $"Missing explicit discount factor for payment {p.PaymentAt:O}.");
                return new SidePaymentFactor(p, df, snapshot, DiscountFactorSource.Explicit);
            })];
        }
    }

    private static void AssertExactRunParity(ConnectedGroupedRiskRun actual, ConnectedGroupedRiskRun reference, string label)
    {
        Require(actual.Groups.Length == reference.Groups.Length, $"{label}: group count mismatch.");
        for (var g = 0; g < actual.Groups.Length; g++)
        {
            var ag = actual.Groups[g];
            var rg = reference.Groups[g];
            Require(ag.BaseValues.SequenceEqual(rg.BaseValues), $"{label}: group {g} BaseValues mismatch.");
            Require(ag.BasePositions.SequenceEqual(rg.BasePositions), $"{label}: group {g} BasePositions mismatch.");
            Require(ag.Factors.Length == rg.Factors.Length, $"{label}: group {g} factor count mismatch.");
            for (var f = 0; f < ag.Factors.Length; f++)
            {
                var af = ag.Factors[f];
                var rf = rg.Factors[f];
                Require(af.Totals.SequenceEqual(rf.Totals), $"{label}: group {g} factor {f} Totals mismatch.");
                Require(af.Positions.SequenceEqual(rf.Positions), $"{label}: group {g} factor {f} Positions mismatch.");
            }
        }
    }

    private static void CheckSideLevelCsrAndSharedSideReuse()
    {
        var rev = new DefinitionRevision(MakeId(1, 1), MakeId(2, 1));
        var refRev = new ReferenceRevision(MakeId(3, 1), MakeId(4, 1));
        ReferenceKey R(string c) => new(refRev, c);
        CurveKey C(string c) => new(rev, c);
        var one = ExactDecimal.Parse("1");
        var negOne = ExactDecimal.Parse("-1");
        var at = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var from = new DateOnly(2026, 3, 1);
        var to = new DateOnly(2026, 4, 1);
        var exp = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        var payAt = exp.AddDays(15);

        var usd = R("USD");
        var qty = new QuantitySpecification(R("MWh"), R("power"), R("energy"), R("MWh"), R("energy"));
        var outQ = new QuoteSpecification(R("outright"), QuoteKind.Outright, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));
        var basQ = new QuoteSpecification(R("basis"), QuoteKind.Basis, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));

        var contracts = new List<MarketContract>();
        var series = new List<MarketSeries>();
        var curves = new List<Curve>();
        var selections = new List<SelectedObservation>();

        var nextId = 100;
        // Hub curve
        var hubCk = new ContractKey(rev, MakeId(nextId++, 1));
        var hubMc = new MarketContract(hubCk, ContractKind.Forward, from, to, exp, null);
        var hubSk = new SeriesKey(rev, MakeId(nextId++, 1));
        contracts.Add(hubMc);
        series.Add(new MarketSeries(hubSk, hubCk, outQ.Key, null));
        selections.Add(new SelectedObservation(new InputKey(hubSk, InputUse.Variable),
            new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 1)), hubSk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse("45"))));
        var hubCurve = new Curve(C("hub"), outQ.Key, R("hub"), R("peak"), new(SettlementKind.Index, R("idx_hub"), null),
            CurveRule.Direct, [hubCk], [], ObservationRole.TraderMark, R("src"), null);
        curves.Add(hubCurve);

        // 5 nodal curves = hub + basis_i
        const int nodeCount = 5;
        var nodeCurves = new CurveKey[nodeCount];
        var basisCurves = new CurveKey[nodeCount];
        var nodeOutCks = new ContractKey[nodeCount];
        var nodeBasCks = new ContractKey[nodeCount];
        var nodeOutMcs = new MarketContract[nodeCount];
        var nodeFixSeries = new SeriesKey[nodeCount];
        for (var i = 0; i < nodeCount; i++)
        {
            var bck = new ContractKey(rev, MakeId(nextId++, 1));
            var ock = new ContractKey(rev, MakeId(nextId++, 1));
            var omc = new MarketContract(ock, ContractKind.Forward, from, to, exp, null);
            contracts.Add(new MarketContract(bck, ContractKind.Forward, from, to, exp, null));
            contracts.Add(omc);
            var bsk = new SeriesKey(rev, MakeId(nextId++, 1));
            var osk = new SeriesKey(rev, MakeId(nextId++, 1));
            series.Add(new MarketSeries(bsk, bck, basQ.Key, null));
            series.Add(new MarketSeries(osk, ock, outQ.Key, null));
            selections.Add(new SelectedObservation(new InputKey(bsk, InputUse.Variable),
                new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 1)), bsk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse((i - 2).ToString(CultureInfo.InvariantCulture)))));
            var bk = C($"basis_{i}");
            var nk = C($"node_{i}");
            basisCurves[i] = bk; nodeCurves[i] = nk; nodeOutCks[i] = ock; nodeBasCks[i] = bck; nodeOutMcs[i] = omc; nodeFixSeries[i] = osk;
            curves.Add(new Curve(bk, basQ.Key, R($"loc_{i}"), R("peak"), new(SettlementKind.Index, R($"idx_b_{i}"), null),
                CurveRule.Direct, [bck], [], ObservationRole.TraderMark, R("src"), null));
            curves.Add(new Curve(nk, outQ.Key, R($"loc_{i}"), R("peak"), new(SettlementKind.Index, R($"idx_{i}"), null),
                CurveRule.Add, [ock], [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [new(ock, hubCk)]),
                    new(InputSlot.Spread, bk, SourceExpiryRule.RequireLive, [new(ock, bck)])], null, null, null));
        }

        // Leaf FuturesContract on a separate futures curve
        var futSeriesDef = new FuturesSeriesSpecification(R("fut_mar"), qty.Key, usd, one, ExactDecimal.Parse("0.01"),
            R("fut_hub"), R("peak"), from, to, exp, qty.Key, ExactDecimal.Parse("100"), LotBasis.FixedTotal, at.AddDays(-10), "cash");
        var futCk = new ContractKey(rev, MakeId(nextId++, 1));
        var futMc = new MarketContract(futCk, ContractKind.Future, from, to, exp, futSeriesDef.Key);
        var futSk = new SeriesKey(rev, MakeId(nextId++, 1));
        contracts.Add(futMc);
        series.Add(new MarketSeries(futSk, futCk, outQ.Key, null));
        selections.Add(new SelectedObservation(new InputKey(futSk, InputUse.Variable),
            new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 1)), futSk, R("src"), ObservationRole.DailySettlement, PublicationState.Final, at, ExactDecimal.Parse("52"))));
        var futCurve = new Curve(C("fut_curve"), outQ.Key, R("fut_hub"), R("peak"), new(SettlementKind.FutureSeries, null, null),
            CurveRule.Direct, [futCk], [], ObservationRole.DailySettlement, R("src"), null);
        curves.Add(futCurve);

        var model = new CurveModel(rev, refRev, [qty], [outQ, basQ], contracts, curves, [futSeriesDef], [], series);
        var snapshot = new MarketSnapshot(MakeId(99, 1), rev, at, at, InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [.. selections]);
        var cal = new CalendarDefinition(R("cal"), new(2026, 1, 1), new(2028, 1, 1), 0, [], CalendarDefinition.Implementation);
        var calPolicy = SideCalendarPolicy.UseOne(cal, true, true, true);
        var fixedCalPolicy = SideCalendarPolicy.UseOne(cal, true, false, true);

        // One shared Hub FloatingSide reused across 10 fixed/floating swaps AND 5 floating/floating basis swaps!
        var hubFix = new IndexFixing(R("idx_hub"), outQ.Key, from, to, exp, hubSk, R("src"), IndexFixing.SupportedImplementation);
        var sharedHubSide = new FloatingSide(MakeId(nextId++, 1), PriceSettlementSelection.CurveTarget(R("idx_hub")), outQ, new Quantity(one, qty.Key),
            from, to, [hubFix], payAt, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(hubCurve.Key, hubCk), hubMc)], FloatingSide.IndexedImplementation, calPolicy);

        var instruments = new List<Instrument>();
        var positions = new List<RiskPosition>();
        var reqSet = new HashSet<CurveRequest> { new(hubCurve.Key, hubCk), new(futCurve.Key, futCk) };

        // 10 distinct strikes sharing sharedHubSide across 3 books
        for (var k = 0; k < 10; k++)
        {
            var fixedSide = new FixedSide(MakeId(nextId++, 1),
                new UnitPrice(ExactDecimal.Parse((40 + k).ToString(CultureInfo.InvariantCulture)), PriceUnit.FromQuote(outQ)),
                new Quantity(one, qty.Key), from, to, payAt, FixedSide.Implementation, outQ, fixedCalPolicy);
            var swap = new FinancialSwapInstrument(MakeId(nextId++, 1),
                [new SideMembership(fixedSide, negOne), new SideMembership(sharedHubSide, one)],
                FinancialSwapInstrument.Implementation, discounting: false);
            instruments.Add(swap);
            positions.Add(new RiskPosition(MakeId(nextId++, 1), MakeId(nextId++, 1), MakeId(500 + (k % 3), 1), swap.Id,
                new Quantity(ExactDecimal.Parse("10"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)));
        }

        // 5 basis swaps pairing each nodal FloatingSide against sharedHubSide
        for (var i = 0; i < nodeCount; i++)
        {
            var nFix = new IndexFixing(R($"idx_{i}"), outQ.Key, from, to, exp, nodeFixSeries[i], R("src"), IndexFixing.SupportedImplementation);
            var nodeSide = new FloatingSide(MakeId(nextId++, 1), PriceSettlementSelection.CurveTarget(R($"idx_{i}")), outQ, new Quantity(one, qty.Key),
                from, to, [nFix], payAt, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(nodeCurves[i], nodeOutCks[i]), nodeOutMcs[i])], FloatingSide.IndexedImplementation, calPolicy);
            var basisSwap = new FinancialSwapInstrument(MakeId(nextId++, 1),
                [new SideMembership(nodeSide, one), new SideMembership(sharedHubSide, negOne)],
                FinancialSwapInstrument.Implementation, discounting: false);
            instruments.Add(basisSwap);
            reqSet.Add(new CurveRequest(nodeCurves[i], nodeOutCks[i]));
            positions.Add(new RiskPosition(MakeId(nextId++, 1), MakeId(nextId++, 1), MakeId(500 + (i % 3), 1), basisSwap.Id,
                new Quantity(ExactDecimal.Parse("20"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)));
        }

        // Leaf FuturesContract (non-Sided!) in an ExecutionPnl portfolio group alongside the Sided swap portfolio
        var futBinding = new FuturesMarketBinding(MakeId(nextId++, 1), new CurveRequest(futCurve.Key, futCk), futMc, futSeriesDef, outQ, "cash", FuturesMarketBinding.Implementation);
        var futTrade = new Trade(MakeId(nextId++, 1), MakeId(500, 1),
            [FuturesExecution.Bind(MakeId(nextId++, 1), futBinding, ExactDecimal.Parse("3"), new UnitPrice(ExactDecimal.Parse("50"), outQ), at, FuturesSettlementState.Unprocessed)]);

        var requests = reqSet.ToImmutableArray();
        var ctx = new ResolvedCalculationContext(MakeId(200, 1), "side-csr-test", at, at, at, at);
        var exported = model.Compile(snapshot, requests, false, ctx);
        var roots = requests.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray();
        var plan = ConnectedCurves.Compile(exported.Definitions, roots, ctx, new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
        var baseScenario = ConnectedScenario.Base(plan);
        var connVal = ConnectedValuation.Prepare(baseScenario, snapshot);
        var swapSetup = new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, new ExplicitDiscounting(one, DiscountFactorSource.Undiscounted));
        var swapPortfolio = new ValuationPortfolio([.. instruments], [.. positions], swapSetup);
        var futSetup = new ValuationSetup(ValuationMeasure.ExecutionPnl, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty.Add(futBinding.Instrument.Id, futBinding), null);
        var futPortfolio = ValuationPortfolio.FromTrades([futTrade], futSetup);
        var bindings = requests.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]);
        var authority = model.Build(snapshot, []);
        var prepared = RiskEngine.PrepareConnected(connVal, bindings, [swapPortfolio, futPortfolio], authority);

        // Directly inspect PortfolioRiskIndex Side-level CSR structure on both groups
        var swapBase = swapPortfolio.PV(prepared.Market, prepared.Contracts[0]);
        var swapIndex = ValuationPortfolio.PortfolioRiskIndex.TryBuild(swapPortfolio, prepared.Contracts[0], prepared.Market, swapBase);
        Require(swapIndex is not null, "PortfolioRiskIndex.TryBuild must succeed on Sided swap portfolio.");
        // Unique indexed floating Sides with curve deps: 1 sharedHubSide + 5 nodeSides = 6 (fixedSides have 0 curve deps; sharedHubSide indexed ONCE!)
        Require(swapIndex!.IndexedSideCount == 6, $"Expected 6 unique curve-dependent indexed Sides (1 shared hub + 5 nodal), got {swapIndex.IndexedSideCount}.");
        // sharedHubSide fans out to all 15 swaps; each of 5 nodeSides links to 1 swap => 15 + 5 = 20 side->scope links!
        Require(swapIndex.IndexedSideScopeLinks == 20, $"Expected 20 side->scope CSR links (15 shared hub + 5 nodal), got {swapIndex.IndexedSideScopeLinks}.");
        Require(swapIndex.DirectNodeScopeLinks == 0, $"Expected 0 direct residual node->scope links when all Sided deps are indexed by Side, got {swapIndex.DirectNodeScopeLinks}.");

        var futBase = futPortfolio.PV(prepared.Market, prepared.Contracts[1]);
        var futIndex = ValuationPortfolio.PortfolioRiskIndex.TryBuild(futPortfolio, prepared.Contracts[1], prepared.Market, futBase);
        Require(futIndex is not null, "PortfolioRiskIndex.TryBuild must succeed on leaf FuturesContract portfolio.");
        Require(futIndex!.IndexedSideCount == 0 && futIndex.DirectNodeScopeLinks == 1,
            $"Leaf FuturesContract must have 0 indexed Sides and 1 direct node->scope link; got sides={futIndex.IndexedSideCount}, direct={futIndex.DirectNodeScopeLinks}.");

        // Run bumps on hub, basis_2, and fut_curve
        var hubBump = new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubCurve.Key, hubCk), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention);
        var basisBump = new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(basisCurves[2], nodeBasCks[2]), PriceUnit.FromQuote(basQ), ExactDecimal.Parse("0.5"), ConnectedRiskBump.Convention);
        var futBump = new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(futCurve.Key, futCk), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention);

        var booksEnabled = RiskEngine.CalculateExactCore(prepared, [hubBump, basisBump, futBump], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, maxDegreeOfParallelism: 1, enableCancellationSkipping: true);
        var booksDisabled = RiskEngine.CalculateExactCore(prepared, [hubBump, basisBump, futBump], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, maxDegreeOfParallelism: 1, enableCancellationSkipping: false);
        var holdingsEnabled = RiskEngine.CalculateExactCore(prepared, [hubBump, basisBump, futBump], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Holdings, maxDegreeOfParallelism: 1, enableCancellationSkipping: true);

        AssertExactRunParity(booksEnabled, booksDisabled, "Side-level CSR Books enabled vs disabled");
        AssertExactRunParity(holdingsEnabled, RiskEngine.CalculateExactCore(prepared, [hubBump, basisBump, futBump], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Holdings, maxDegreeOfParallelism: 1, enableCancellationSkipping: false), "Side-level CSR Holdings enabled vs disabled");

        var swapGroup = booksEnabled.Groups[0];
        var futGroup = booksEnabled.Groups[1];
        // Hub bump hits all 6 floating sides (sharedHubSide + 5 nodal sides); skips all 5 intra-hub basis swaps!
        Require(swapGroup.Factors[0].UpWork.IndexedSideHits == 6, $"Hub bump should hit 6 indexed Sides, got {swapGroup.Factors[0].UpWork.IndexedSideHits}.");
        Require(swapGroup.Factors[0].UpWork.SkippedCancellations == 5, $"Hub bump should skip all 5 intra-hub basis swaps, got {swapGroup.Factors[0].UpWork.SkippedCancellations}.");
        Require(swapGroup.Factors[0].UpWork.UnitPricerCalls == 10, $"Hub bump should reprice only the 10 fixed/floating swaps, got {swapGroup.Factors[0].UpWork.UnitPricerCalls}.");
        // Basis_2 bump hits 1 indexed nodal Side, 0 skipped cancellations, 1 unit call
        Require(swapGroup.Factors[1].UpWork.IndexedSideHits == 1, $"Basis_2 bump should hit 1 indexed Side, got {swapGroup.Factors[1].UpWork.IndexedSideHits}.");
        Require(swapGroup.Factors[1].UpWork.SkippedCancellations == 0, $"Basis_2 bump must skip 0 cancellations, got {swapGroup.Factors[1].UpWork.SkippedCancellations}.");
        Require(swapGroup.Factors[1].UpWork.UnitPricerCalls == 1, $"Basis_2 bump should reprice 1 swap, got {swapGroup.Factors[1].UpWork.UnitPricerCalls}.");
        // Futures bump hits 0 indexed Sides (leaf instrument!), 0 skipped, 1 unit call in futures group, exact Delta = 3 * 100 = 300!
        Require(futGroup.Factors[2].UpWork.IndexedSideHits == 0, $"Futures bump should hit 0 indexed Sides, got {futGroup.Factors[2].UpWork.IndexedSideHits}.");
        Require(futGroup.Factors[2].UpWork.UnitPricerCalls == 1, $"Futures bump should reprice 1 leaf FuturesContract, got {futGroup.Factors[2].UpWork.UnitPricerCalls}.");
        Require(futGroup.Factors[2].Totals.Single().Values.Delta.Value == ExactMoney.FromMoney(new Money(ExactDecimal.Parse("300"), usd)),
            $"Futures leaf delta mismatch: expected 300, got {futGroup.Factors[2].Totals.Single().Values.Delta.Value.ToExactString()}.");
        Require(swapGroup.Work.SkippedCancellations == 10, $"Expected 10 total skipped cancellations (5 up + 5 down on hub), got {swapGroup.Work.SkippedCancellations}.");
        Require(holdingsEnabled.Groups[0].Work.SkippedCancellations == 10, "Holdings mode must match Books SkippedCancellations.");
    }

    private static void CheckIntraHubCancellationSkippingAndParity()
    {
        var rev = new DefinitionRevision(MakeId(1, 2), MakeId(2, 2));
        var refRev = new ReferenceRevision(MakeId(3, 2), MakeId(4, 2));
        ReferenceKey R(string c) => new(refRev, c);
        CurveKey C(string c) => new(rev, c);
        var one = ExactDecimal.Parse("1");
        var negOne = ExactDecimal.Parse("-1");
        var at = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);

        var usd = R("USD");
        var qty = new QuantitySpecification(R("MWh"), R("power"), R("energy"), R("MWh"), R("energy"));
        var outQ = new QuoteSpecification(R("outright"), QuoteKind.Outright, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));
        var basQ = new QuoteSpecification(R("basis"), QuoteKind.Basis, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));

        const int months = 2;
        const int nodesPerHub = 4;
        var contracts = new List<MarketContract>();
        var series = new List<MarketSeries>();
        var curves = new List<Curve>();
        var selections = new List<SelectedObservation>();
        var nextId = 100;

        var hubACks = new ContractKey[months];
        var hubBCks = new ContractKey[months];
        for (var m = 0; m < months; m++)
        {
            var from = new DateOnly(2026, 3, 1).AddMonths(m);
            var to = from.AddMonths(1);
            var exp = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            hubACks[m] = new ContractKey(rev, MakeId(nextId++, 2));
            hubBCks[m] = new ContractKey(rev, MakeId(nextId++, 2));
            contracts.Add(new MarketContract(hubACks[m], ContractKind.Forward, from, to, exp, null));
            contracts.Add(new MarketContract(hubBCks[m], ContractKind.Forward, from, to, exp, null));
            var skA = new SeriesKey(rev, MakeId(nextId++, 2));
            var skB = new SeriesKey(rev, MakeId(nextId++, 2));
            series.Add(new MarketSeries(skA, hubACks[m], outQ.Key, null));
            series.Add(new MarketSeries(skB, hubBCks[m], outQ.Key, null));
            selections.Add(new SelectedObservation(new InputKey(skA, InputUse.Variable),
                new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 2)), skA, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse((40 + 2 * m).ToString(CultureInfo.InvariantCulture)))));
            selections.Add(new SelectedObservation(new InputKey(skB, InputUse.Variable),
                new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 2)), skB, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse((55 + 2 * m).ToString(CultureInfo.InvariantCulture)))));
        }
        var hubACurve = new Curve(C("hub_a"), outQ.Key, R("hub_a"), R("peak"), new(SettlementKind.Index, R("idx_ha"), null), CurveRule.Direct, [.. hubACks], [], ObservationRole.TraderMark, R("src"), null);
        var hubBCurve = new Curve(C("hub_b"), outQ.Key, R("hub_b"), R("peak"), new(SettlementKind.Index, R("idx_hb"), null), CurveRule.Direct, [.. hubBCks], [], ObservationRole.TraderMark, R("src"), null);
        curves.Add(hubACurve);
        curves.Add(hubBCurve);

        (CurveKey Curve, CurveKey Basis, ContractKey[] OutCks, ContractKey[] BasCks, MarketContract[] OutMcs, SeriesKey[] FixSeries) AddNode(string name, CurveKey parentHub, ContractKey[] parentCks, decimal baseSpread)
        {
            var oCks = new ContractKey[months];
            var bCks = new ContractKey[months];
            var oMcs = new MarketContract[months];
            var fSks = new SeriesKey[months];
            var pMaps = new ConstituentMapping[months];
            var bMaps = new ConstituentMapping[months];
            for (var m = 0; m < months; m++)
            {
                var from = new DateOnly(2026, 3, 1).AddMonths(m);
                var to = from.AddMonths(1);
                var exp = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                bCks[m] = new ContractKey(rev, MakeId(nextId++, 2));
                oCks[m] = new ContractKey(rev, MakeId(nextId++, 2));
                oMcs[m] = new MarketContract(oCks[m], ContractKind.Forward, from, to, exp, null);
                contracts.Add(new MarketContract(bCks[m], ContractKind.Forward, from, to, exp, null));
                contracts.Add(oMcs[m]);
                var bsk = new SeriesKey(rev, MakeId(nextId++, 2));
                var osk = new SeriesKey(rev, MakeId(nextId++, 2));
                fSks[m] = osk;
                series.Add(new MarketSeries(bsk, bCks[m], basQ.Key, null));
                series.Add(new MarketSeries(osk, oCks[m], outQ.Key, null));
                selections.Add(new SelectedObservation(new InputKey(bsk, InputUse.Variable),
                    new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 2)), bsk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse((baseSpread + m).ToString(CultureInfo.InvariantCulture)))));
                pMaps[m] = new ConstituentMapping(oCks[m], parentCks[m]);
                bMaps[m] = new ConstituentMapping(oCks[m], bCks[m]);
            }
            var bk = C($"b_{name}");
            var nk = C($"n_{name}");
            curves.Add(new Curve(bk, basQ.Key, R($"loc_{name}"), R("peak"), new(SettlementKind.Index, R($"idx_b_{name}"), null), CurveRule.Direct, [.. bCks], [], ObservationRole.TraderMark, R("src"), null));
            curves.Add(new Curve(nk, outQ.Key, R($"loc_{name}"), R("peak"), new(SettlementKind.Index, R($"idx_{name}"), null), CurveRule.Add, [.. oCks],
                [new(InputSlot.Base, parentHub, SourceExpiryRule.RequireLive, [.. pMaps]), new(InputSlot.Spread, bk, SourceExpiryRule.RequireLive, [.. bMaps])], null, null, null));
            return (nk, bk, oCks, bCks, oMcs, fSks);
        }

        var nodesA = Enumerable.Range(0, nodesPerHub).Select(i => AddNode($"a{i}", hubACurve.Key, hubACks, i * 1.5m - 2.0m)).ToArray();
        var nodeB0 = AddNode("b0", hubBCurve.Key, hubBCks, 3.25m);

        var model = new CurveModel(rev, refRev, [qty], [outQ, basQ], contracts, curves, [], [], series);
        var snapshot = new MarketSnapshot(MakeId(99, 2), rev, at, at, InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [.. selections]);
        var cal = new CalendarDefinition(R("cal"), new(2026, 1, 1), new(2028, 1, 1), 0, [], CalendarDefinition.Implementation);
        var calPolicy = SideCalendarPolicy.UseOne(cal, true, true, true);

        FloatingSide MakeSide((CurveKey Curve, CurveKey Basis, ContractKey[] OutCks, ContractKey[] BasCks, MarketContract[] OutMcs, SeriesKey[] FixSeries) node, string idxName, int m, UnitPrice? spread = null)
        {
            var mc = node.OutMcs[m];
            var fix = new IndexFixing(R(idxName), outQ.Key, mc.DeliveryFrom, mc.DeliveryTo, mc.Expiry, node.FixSeries[m], R("src"), IndexFixing.SupportedImplementation);
            return new FloatingSide(MakeId(nextId++, 2), PriceSettlementSelection.CurveTarget(R(idxName)), outQ, new Quantity(one, qty.Key),
                mc.DeliveryFrom, mc.DeliveryTo, [fix], mc.Expiry.AddDays(15), FloatingAveraging.MonthlyIndexPrice,
                [new SwapProjection(new CurveRequest(node.Curve, node.OutCks[m]), mc)], FloatingSide.IndexedImplementation, calPolicy, spread: spread);
        }

        var instruments = new List<Instrument>();
        var positions = new List<RiskPosition>();
        var reqSet = new HashSet<CurveRequest>();

        // 3 intra-hub A spreads in month 0 (including one with a constant leg spread adder!) + 1 intra-hub A spread in month 1
        var intraSpreads = new[]
        {
            (0, 1, 0, (UnitPrice?)null),
            (1, 2, 0, new UnitPrice(ExactDecimal.Parse("0.75"), PriceUnit.FromQuote(outQ))),
            (2, 3, 0, (UnitPrice?)null),
            (0, 3, 1, (UnitPrice?)null)
        };
        foreach (var (sink, src, m, sp) in intraSpreads)
        {
            var s0 = MakeSide(nodesA[sink], $"idx_a{sink}", m, sp);
            var s1 = MakeSide(nodesA[src], $"idx_a{src}", m);
            var inst = new FinancialSwapInstrument(MakeId(nextId++, 2), [new SideMembership(s0, one), new SideMembership(s1, negOne)], FinancialSwapInstrument.Implementation, discounting: false);
            instruments.Add(inst);
            reqSet.Add(new CurveRequest(nodesA[sink].Curve, nodesA[sink].OutCks[m]));
            reqSet.Add(new CurveRequest(nodesA[src].Curve, nodesA[src].OutCks[m]));
            positions.Add(new RiskPosition(MakeId(nextId++, 2), MakeId(nextId++, 2), MakeId(500, 2), inst.Id,
                new Quantity(ExactDecimal.Parse("50"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)));
        }

        // 1 cross-hub spread (a0 - b0, month 0) — MUST NOT skip on hub_a bump!
        var crossSink = MakeSide(nodesA[0], "idx_a0", 0);
        var crossSrc = MakeSide(nodeB0, "idx_b0", 0);
        var crossSwap = new FinancialSwapInstrument(MakeId(nextId++, 2), [new SideMembership(crossSink, one), new SideMembership(crossSrc, negOne)], FinancialSwapInstrument.Implementation, discounting: false);
        instruments.Add(crossSwap);
        reqSet.Add(new CurveRequest(nodeB0.Curve, nodeB0.OutCks[0]));
        positions.Add(new RiskPosition(MakeId(nextId++, 2), MakeId(nextId++, 2), MakeId(501, 2), crossSwap.Id,
            new Quantity(ExactDecimal.Parse("30"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)));

        var requests = reqSet.ToImmutableArray();
        var ctx = new ResolvedCalculationContext(MakeId(200, 2), "cancel-parity", at, at, at, at);
        var exported = model.Compile(snapshot, requests, false, ctx);
        var roots = requests.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray();
        var plan = ConnectedCurves.Compile(exported.Definitions, roots, ctx, new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
        var prepared = RiskEngine.PrepareConnected(ConnectedValuation.Prepare(ConnectedScenario.Base(plan), snapshot),
            requests.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]),
            [new ValuationPortfolio([.. instruments], [.. positions], new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, new ExplicitDiscounting(one, DiscountFactorSource.Undiscounted)))],
            model.Build(snapshot, []));

        var bumps = ImmutableArray.Create(
            new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubACurve.Key, hubACks[0]), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention),
            new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubACurve.Key, hubACks[1]), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention),
            new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(nodesA[0].Basis, nodesA[0].BasCks[0]), PriceUnit.FromQuote(basQ), ExactDecimal.Parse("0.5"), ConnectedRiskBump.Convention),
            new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubBCurve.Key, hubBCks[0]), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention));

        // Compare Books & Holdings, sequential (1T) & parallel (4T), enabled vs disabled
        foreach (var detail in new[] { RiskDetail.Books, RiskDetail.Holdings })
        {
            var seqEnabled = RiskEngine.CalculateExactCore(prepared, bumps, [], RiskEngine.ExactNumericalPolicy, default, detail, maxDegreeOfParallelism: 1, enableCancellationSkipping: true);
            var parEnabled = RiskEngine.CalculateExactCore(prepared, bumps, [], RiskEngine.ExactNumericalPolicy, default, detail, maxDegreeOfParallelism: 4, enableCancellationSkipping: true);
            var seqDisabled = RiskEngine.CalculateExactCore(prepared, bumps, [], RiskEngine.ExactNumericalPolicy, default, detail, maxDegreeOfParallelism: 1, enableCancellationSkipping: false);

            AssertExactRunParity(seqEnabled, seqDisabled, $"Intra-hub {detail} seq enabled vs disabled");
            AssertExactRunParity(parEnabled, seqDisabled, $"Intra-hub {detail} par enabled vs disabled");

            var g = seqEnabled.Groups.Single();
            // Factor 0 (hub_a m=0): 3 intra-hub m=0 spreads skipped (up+down = 6), 1 cross-hub repriced (UnitPricerCalls == 1 each)!
            Require(g.Factors[0].UpWork.SkippedCancellations == 3 && g.Factors[0].DownWork.SkippedCancellations == 3,
                $"Expected 3 skipped cancellations on hub_a m=0 ({detail}), got up={g.Factors[0].UpWork.SkippedCancellations}, down={g.Factors[0].DownWork.SkippedCancellations}.");
            Require(g.Factors[0].UpWork.UnitPricerCalls == 1 && g.Factors[0].DownWork.UnitPricerCalls == 1,
                $"Only the 1 cross-hub spread should reprice on hub_a m=0 ({detail}); got up={g.Factors[0].UpWork.UnitPricerCalls}.");
            // Factor 1 (hub_a m=1): 1 intra-hub m=1 spread skipped, 0 repriced!
            Require(g.Factors[1].UpWork.SkippedCancellations == 1 && g.Factors[1].UpWork.UnitPricerCalls == 0,
                $"Expected 1 skipped and 0 repriced on hub_a m=1 ({detail}).");
            // Factor 2 (basis a0 m=0): 0 skipped, 2 spreads touching a0 repriced!
            Require(g.Factors[2].UpWork.SkippedCancellations == 0 && g.Factors[2].UpWork.UnitPricerCalls == 2,
                $"Expected 0 skipped and 2 repriced on basis a0 m=0 ({detail}).");
            // Factor 3 (hub_b m=0): 0 skipped, 1 cross-hub spread repriced!
            Require(g.Factors[3].UpWork.SkippedCancellations == 0 && g.Factors[3].UpWork.UnitPricerCalls == 1,
                $"Expected 0 skipped and 1 repriced on hub_b m=0 ({detail}).");
            Require(parEnabled.Work.SkippedCancellations == seqEnabled.Work.SkippedCancellations &&
                parEnabled.Work.IndexedSideHits == seqEnabled.Work.IndexedSideHits,
                $"Parallel and sequential telemetry must match identically ({detail}).");
        }
    }

    private static void CheckCancellationSkippingSafetyInvariants()
    {
        var rev = new DefinitionRevision(MakeId(1, 3), MakeId(2, 3));
        var refRev = new ReferenceRevision(MakeId(3, 3), MakeId(4, 3));
        ReferenceKey R(string c) => new(refRev, c);
        CurveKey C(string c) => new(rev, c);
        var one = ExactDecimal.Parse("1");
        var negOne = ExactDecimal.Parse("-1");
        var at = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);

        var usd = R("USD");
        var qty = new QuantitySpecification(R("MWh"), R("power"), R("energy"), R("MWh"), R("energy"));
        var outQ = new QuoteSpecification(R("outright"), QuoteKind.Outright, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));
        var basQ = new QuoteSpecification(R("basis"), QuoteKind.Basis, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));
        var multQ = new QuoteSpecification(R("outright_scaled"), QuoteKind.Outright, usd, qty.Key, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));
        var scaleValSpec = new ValueSpecification(R("scale_param"), NumericKind.Dimensionless, null, null, ExactDecimal.Parse("0"), ExactDecimal.Parse("10"));

        var from0 = new DateOnly(2026, 3, 1);
        var to0 = new DateOnly(2026, 4, 1);
        var exp0 = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        var from1 = new DateOnly(2026, 4, 1);
        var to1 = new DateOnly(2026, 5, 1);
        var exp1 = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

        var nextId = 100;
        var hubCk0 = new ContractKey(rev, MakeId(nextId++, 3));
        var hubCk1 = new ContractKey(rev, MakeId(nextId++, 3));
        var b1Ck0 = new ContractKey(rev, MakeId(nextId++, 3));
        var b1Ck1 = new ContractKey(rev, MakeId(nextId++, 3));
        var n1Ck0 = new ContractKey(rev, MakeId(nextId++, 3));
        var n1Ck1 = new ContractKey(rev, MakeId(nextId++, 3));
        var b2Ck0 = new ContractKey(rev, MakeId(nextId++, 3));
        var b2Ck1 = new ContractKey(rev, MakeId(nextId++, 3));
        var n2Ck0 = new ContractKey(rev, MakeId(nextId++, 3));
        var n2Ck1 = new ContractKey(rev, MakeId(nextId++, 3));
        var bsCk0 = new ContractKey(rev, MakeId(nextId++, 3));
        var nsCk0 = new ContractKey(rev, MakeId(nextId++, 3));

        var n1Mc0 = new MarketContract(n1Ck0, ContractKind.Forward, from0, to0, exp0, null);
        var n1Mc1 = new MarketContract(n1Ck1, ContractKind.Forward, from1, to1, exp1, null);
        var n2Mc0 = new MarketContract(n2Ck0, ContractKind.Forward, from0, to0, exp0, null);
        var n2Mc1 = new MarketContract(n2Ck1, ContractKind.Forward, from1, to1, exp1, null);
        var nsMc0 = new MarketContract(nsCk0, ContractKind.Forward, from0, to0, exp0, null);

        var hubSk0 = new SeriesKey(rev, MakeId(nextId++, 3));
        var hubSk1 = new SeriesKey(rev, MakeId(nextId++, 3));
        var b1Sk0 = new SeriesKey(rev, MakeId(nextId++, 3));
        var b1Sk1 = new SeriesKey(rev, MakeId(nextId++, 3));
        var n1Sk0 = new SeriesKey(rev, MakeId(nextId++, 3));
        var n1Sk1 = new SeriesKey(rev, MakeId(nextId++, 3));
        var b2Sk0 = new SeriesKey(rev, MakeId(nextId++, 3));
        var b2Sk1 = new SeriesKey(rev, MakeId(nextId++, 3));
        var n2Sk0 = new SeriesKey(rev, MakeId(nextId++, 3));
        var n2Sk1 = new SeriesKey(rev, MakeId(nextId++, 3));
        var bsSk0 = new SeriesKey(rev, MakeId(nextId++, 3));
        var nsSk0 = new SeriesKey(rev, MakeId(nextId++, 3));
        var paramSk = new SeriesKey(rev, MakeId(nextId++, 3));

        SelectedObservation Obs(SeriesKey sk, string val, ObservationRole role = ObservationRole.TraderMark) =>
            new(new InputKey(sk, InputUse.Variable), new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 3)), sk, R("src"), role, PublicationState.Final, at, ExactDecimal.Parse(val)));

        var hubCurve = new Curve(C("hub"), outQ.Key, R("hub"), R("peak"), new(SettlementKind.Index, R("idx_hub"), null), CurveRule.Direct, [hubCk0, hubCk1], [], ObservationRole.TraderMark, R("src"), null);
        var b1Curve = new Curve(C("b1"), basQ.Key, R("l1"), R("peak"), new(SettlementKind.Index, R("idx_b1"), null), CurveRule.Direct, [b1Ck0, b1Ck1], [], ObservationRole.TraderMark, R("src"), null);
        var n1Curve = new Curve(C("n1"), outQ.Key, R("l1"), R("peak"), new(SettlementKind.Index, R("idx_n1"), null), CurveRule.Add, [n1Ck0, n1Ck1],
            [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [new(n1Ck0, hubCk0), new(n1Ck1, hubCk1)]),
             new(InputSlot.Spread, b1Curve.Key, SourceExpiryRule.RequireLive, [new(n1Ck0, b1Ck0), new(n1Ck1, b1Ck1)])], null, null, null);
        var b2Curve = new Curve(C("b2"), basQ.Key, R("l2"), R("peak"), new(SettlementKind.Index, R("idx_b2"), null), CurveRule.Direct, [b2Ck0, b2Ck1], [], ObservationRole.TraderMark, R("src"), null);
        var n2Curve = new Curve(C("n2"), outQ.Key, R("l2"), R("peak"), new(SettlementKind.Index, R("idx_n2"), null), CurveRule.Add, [n2Ck0, n2Ck1],
            [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [new(n2Ck0, hubCk0), new(n2Ck1, hubCk1)]),
             new(InputSlot.Spread, b2Curve.Key, SourceExpiryRule.RequireLive, [new(n2Ck0, b2Ck0), new(n2Ck1, b2Ck1)])], null, null, null);
        // Scaled child curve: n_scaled = 1.25 * hub + bs (scale != 1!)
        var bsCurve = new Curve(C("bs"), basQ.Key, R("ls"), R("peak"), new(SettlementKind.Index, R("idx_bs"), null), CurveRule.Direct, [bsCk0], [], ObservationRole.TraderMark, R("src"), null);
        var nsCurve = new Curve(C("ns"), outQ.Key, R("ls"), R("peak"), new(SettlementKind.Index, R("idx_ns"), null), CurveRule.ScaleAdd, [nsCk0],
            [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [new(nsCk0, hubCk0)]),
             new(InputSlot.Spread, bsCurve.Key, SourceExpiryRule.RequireLive, [new(nsCk0, bsCk0)])],
            null, null, new NumericInput(paramSk, null, null, ObservationRole.Parameter, R("src")));

        var model = new CurveModel(rev, refRev, [qty], [outQ, basQ, multQ],
            [new(hubCk0, ContractKind.Forward, from0, to0, exp0, null), new(hubCk1, ContractKind.Forward, from1, to1, exp1, null),
             new(b1Ck0, ContractKind.Forward, from0, to0, exp0, null), new(b1Ck1, ContractKind.Forward, from1, to1, exp1, null), n1Mc0, n1Mc1,
             new(b2Ck0, ContractKind.Forward, from0, to0, exp0, null), new(b2Ck1, ContractKind.Forward, from1, to1, exp1, null), n2Mc0, n2Mc1,
             new(bsCk0, ContractKind.Forward, from0, to0, exp0, null), nsMc0],
            [hubCurve, b1Curve, n1Curve, b2Curve, n2Curve, bsCurve, nsCurve], [], [scaleValSpec],
            [new(hubSk0, hubCk0, outQ.Key, null), new(hubSk1, hubCk1, outQ.Key, null),
             new(b1Sk0, b1Ck0, basQ.Key, null), new(b1Sk1, b1Ck1, basQ.Key, null), new(n1Sk0, n1Ck0, outQ.Key, null), new(n1Sk1, n1Ck1, outQ.Key, null),
             new(b2Sk0, b2Ck0, basQ.Key, null), new(b2Sk1, b2Ck1, basQ.Key, null), new(n2Sk0, n2Ck0, outQ.Key, null), new(n2Sk1, n2Ck1, outQ.Key, null),
             new(bsSk0, bsCk0, basQ.Key, null), new(nsSk0, nsCk0, outQ.Key, null), new(paramSk, null, null, scaleValSpec.Key)]);

        var snapshot = new MarketSnapshot(MakeId(99, 3), rev, at, at, InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [
            Obs(hubSk0, "40"), Obs(hubSk1, "42"), Obs(b1Sk0, "2"), Obs(b1Sk1, "3"), Obs(b2Sk0, "-1"), Obs(b2Sk1, "1"),
            Obs(bsSk0, "0.5"), Obs(paramSk, "1.25", ObservationRole.Parameter)
        ]);
        var cal = new CalendarDefinition(R("cal"), new(2026, 1, 1), new(2028, 1, 1), 0, [], CalendarDefinition.Implementation);
        var calPolicy = SideCalendarPolicy.UseOne(cal, true, true, true);

        var payA = exp0.AddDays(15);
        var payB = exp0.AddDays(25);
        var pay1 = exp1.AddDays(15);

        // (1) Scaled child spread: ns (1.25 * hub) - n1 (1.0 * hub) -> net shift = +0.25 != 0 -> MUST NOT skip!
        var sideScaled = new FloatingSide(MakeId(nextId++, 3), PriceSettlementSelection.CurveTarget(R("idx_ns")), outQ, new Quantity(one, qty.Key),
            from0, to0, [new IndexFixing(R("idx_ns"), outQ.Key, from0, to0, exp0, nsSk0, R("src"), IndexFixing.SupportedImplementation)],
            payA, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(nsCurve.Key, nsCk0), nsMc0)], FloatingSide.IndexedImplementation, calPolicy);
        var sideN1 = new FloatingSide(MakeId(nextId++, 3), PriceSettlementSelection.CurveTarget(R("idx_n1")), outQ, new Quantity(one, qty.Key),
            from0, to0, [new IndexFixing(R("idx_n1"), outQ.Key, from0, to0, exp0, n1Sk0, R("src"), IndexFixing.SupportedImplementation)],
            payA, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n1Curve.Key, n1Ck0), n1Mc0)], FloatingSide.IndexedImplementation, calPolicy);
        var scaledSwap = new FinancialSwapInstrument(MakeId(nextId++, 3), [new SideMembership(sideScaled, one), new SideMembership(sideN1, negOne)], FinancialSwapInstrument.Implementation, discounting: true);

        // (2) Asymmetric quantity-ratio ScheduledFinancialSwap: QuantityRatio 1 vs 3/2 -> MUST NOT skip!
        var schedSide0 = new FloatingSide(MakeId(nextId++, 3), PriceSettlementSelection.CurveTarget(R("idx_n1")), outQ, new Quantity(one, qty.Key),
            [new FloatingSidePeriod(from0, to0, exp0, payA, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n1Curve.Key, n1Ck0), n1Mc0)], [new IndexFixing(R("idx_n1"), outQ.Key, from0, to0, exp0, n1Sk0, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(1, 2), FloatingSide.IndexedImplementation),
             new FloatingSidePeriod(from1, to1, exp1, pay1, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n1Curve.Key, n1Ck1), n1Mc1)], [new IndexFixing(R("idx_n1"), outQ.Key, from1, to1, exp1, n1Sk1, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(1, 2), FloatingSide.IndexedImplementation)], calPolicy);
        var schedSide1 = new FloatingSide(MakeId(nextId++, 3), PriceSettlementSelection.CurveTarget(R("idx_n2")), outQ, new Quantity(one, qty.Key),
            [new FloatingSidePeriod(from0, to0, exp0, payA, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n2Curve.Key, n2Ck0), n2Mc0)], [new IndexFixing(R("idx_n2"), outQ.Key, from0, to0, exp0, n2Sk0, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(1, 2), FloatingSide.IndexedImplementation),
             new FloatingSidePeriod(from1, to1, exp1, pay1, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n2Curve.Key, n2Ck1), n2Mc1)], [new IndexFixing(R("idx_n2"), outQ.Key, from1, to1, exp1, n2Sk1, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(1, 2), FloatingSide.IndexedImplementation)], calPolicy);
        var asymRatioSwap = new ScheduledFinancialSwap(MakeId(nextId++, 3),
            [new SideMembership(schedSide0, one, ExactRatio.One), new SideMembership(schedSide1, negOne, new ExactRatio(3, 2))],
            discounting: true, ScheduledFinancialSwap.Implementation);

        // (3) Differing monthly allocations on ScheduledFinancialSwap: [1/3, 2/3] vs [2/3, 1/3] -> MUST NOT skip!
        var allocSide0 = new FloatingSide(MakeId(nextId++, 3), PriceSettlementSelection.CurveTarget(R("idx_n1")), outQ, new Quantity(one, qty.Key),
            [new FloatingSidePeriod(from0, to0, exp0, payA, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n1Curve.Key, n1Ck0), n1Mc0)], [new IndexFixing(R("idx_n1"), outQ.Key, from0, to0, exp0, n1Sk0, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(1, 3), FloatingSide.IndexedImplementation),
             new FloatingSidePeriod(from1, to1, exp1, pay1, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n1Curve.Key, n1Ck1), n1Mc1)], [new IndexFixing(R("idx_n1"), outQ.Key, from1, to1, exp1, n1Sk1, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(2, 3), FloatingSide.IndexedImplementation)], calPolicy);
        var allocSide1 = new FloatingSide(MakeId(nextId++, 3), PriceSettlementSelection.CurveTarget(R("idx_n2")), outQ, new Quantity(one, qty.Key),
            [new FloatingSidePeriod(from0, to0, exp0, payA, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n2Curve.Key, n2Ck0), n2Mc0)], [new IndexFixing(R("idx_n2"), outQ.Key, from0, to0, exp0, n2Sk0, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(2, 3), FloatingSide.IndexedImplementation),
             new FloatingSidePeriod(from1, to1, exp1, pay1, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n2Curve.Key, n2Ck1), n2Mc1)], [new IndexFixing(R("idx_n2"), outQ.Key, from1, to1, exp1, n2Sk1, R("src"), IndexFixing.SupportedImplementation)], null, null, null, null, new ExactRatio(1, 3), FloatingSide.IndexedImplementation)], calPolicy);
        var diffAllocSwap = new ScheduledFinancialSwap(MakeId(nextId++, 3),
            [new SideMembership(allocSide0, one, ExactRatio.One), new SideMembership(allocSide1, negOne, ExactRatio.One)],
            discounting: true, ScheduledFinancialSwap.Implementation);

        // (4) Differing payment dates & discount factors: payA (DF=0.99) vs payB (DF=0.98) -> MUST NOT skip!
        var sideN2PayB = new FloatingSide(MakeId(nextId++, 3), PriceSettlementSelection.CurveTarget(R("idx_n2")), outQ, new Quantity(one, qty.Key),
            from0, to0, [new IndexFixing(R("idx_n2"), outQ.Key, from0, to0, exp0, n2Sk0, R("src"), IndexFixing.SupportedImplementation)],
            payB, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(n2Curve.Key, n2Ck0), n2Mc0)], FloatingSide.IndexedImplementation, calPolicy);
        var diffDiscountSwap = new FinancialSwapInstrument(MakeId(nextId++, 3), [new SideMembership(sideN1, one), new SideMembership(sideN2PayB, negOne)], FinancialSwapInstrument.Implementation, discounting: true);

        // (5) Nonlinear SidedInstrument (custom quadratic payoff on n1 & n2) -> MUST NOT skip!
        var nonlinearInst = new NonlinearSpreadInstrument(MakeId(nextId++, 3), sideN1, new CurveRequest(n1Curve.Key, n1Ck0), new CurveRequest(n2Curve.Key, n2Ck0));

        var discounting = new PerPaymentDateDiscounting(ImmutableDictionary<DateTimeOffset, ExactDecimal>.Empty
            .Add(payA, ExactDecimal.Parse("0.99"))
            .Add(payB, ExactDecimal.Parse("0.98"))
            .Add(pay1, ExactDecimal.Parse("0.97")));

        var allInsts = new Instrument[] { scaledSwap, asymRatioSwap, diffAllocSwap, diffDiscountSwap, nonlinearInst };
        var allPositions = allInsts.Select((inst, idx) => new RiskPosition(MakeId(nextId++, 3), MakeId(nextId++, 3), MakeId(600 + idx, 3), inst.Id,
            new Quantity(ExactDecimal.Parse("10"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd))).ToImmutableArray();
        var reqs = ImmutableArray.Create(
            new CurveRequest(nsCurve.Key, nsCk0),
            new CurveRequest(n1Curve.Key, n1Ck0), new CurveRequest(n1Curve.Key, n1Ck1),
            new CurveRequest(n2Curve.Key, n2Ck0), new CurveRequest(n2Curve.Key, n2Ck1));

        var ctx = new ResolvedCalculationContext(MakeId(200, 3), "safety-invariants", at, at, at, at);
        var exported = model.Compile(snapshot, reqs, false, ctx);
        var roots = reqs.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray();
        var plan = ConnectedCurves.Compile(exported.Definitions, roots, ctx, new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
        var prepared = RiskEngine.PrepareConnected(ConnectedValuation.Prepare(ConnectedScenario.Base(plan), snapshot),
            reqs.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]),
            [new ValuationPortfolio([.. allInsts], allPositions, new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, discounting))],
            model.Build(snapshot, []));

        var hubBump0 = new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubCurve.Key, hubCk0), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention);
        var enabledBooks = RiskEngine.CalculateExactCore(prepared, [hubBump0], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, 1, enableCancellationSkipping: true);
        var disabledBooks = RiskEngine.CalculateExactCore(prepared, [hubBump0], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, 1, enableCancellationSkipping: false);
        var enabledHoldings = RiskEngine.CalculateExactCore(prepared, [hubBump0], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Holdings, 1, enableCancellationSkipping: true);
        var disabledHoldings = RiskEngine.CalculateExactCore(prepared, [hubBump0], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Holdings, 1, enableCancellationSkipping: false);

        AssertExactRunParity(enabledBooks, disabledBooks, "Safety invariants Books");
        AssertExactRunParity(enabledHoldings, disabledHoldings, "Safety invariants Holdings");
        Require(enabledBooks.Work.SkippedCancellations == 0, $"NONE of the 5 non-qualifying instruments may be skipped; got {enabledBooks.Work.SkippedCancellations}.");
        Require(enabledHoldings.Work.SkippedCancellations == 0, $"Holdings must also skip 0 of the 5 non-qualifying instruments; got {enabledHoldings.Work.SkippedCancellations}.");
        // Verify every single one of the 5 books has NON-ZERO hub delta (proving a skip would have been wrong!)
        foreach (var total in enabledBooks.Groups.Single().Factors[0].Totals)
            Require(total.Values.Delta.Value != ExactMoney.Zero(usd), $"Safety check book {total.BookId} must have non-zero hub delta.");
    }

    private static void CheckCancellationSkippingPreservesCurveValidation()
    {
        var rev = new DefinitionRevision(MakeId(1, 4), MakeId(2, 4));
        var refRev = new ReferenceRevision(MakeId(3, 4), MakeId(4, 4));
        ReferenceKey R(string c) => new(refRev, c);
        CurveKey C(string c) => new(rev, c);
        var one = ExactDecimal.Parse("1");
        var negOne = ExactDecimal.Parse("-1");
        var at = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var from = new DateOnly(2026, 3, 1);
        var to = new DateOnly(2026, 4, 1);
        var exp = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);

        var usd = R("USD");
        var qty = new QuantitySpecification(R("MWh"), R("power"), R("energy"), R("MWh"), R("energy"));
        // Tight upper quote bound = 100 on outright quote!
        var outQ = new QuoteSpecification(R("outright"), QuoteKind.Outright, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-100"), ExactDecimal.Parse("100"));
        var basQ = new QuoteSpecification(R("basis"), QuoteKind.Basis, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-50"), ExactDecimal.Parse("50"));

        var hubCk = new ContractKey(rev, MakeId(10, 4));
        var b1Ck = new ContractKey(rev, MakeId(11, 4));
        var n1Ck = new ContractKey(rev, MakeId(12, 4));
        var b2Ck = new ContractKey(rev, MakeId(13, 4));
        var n2Ck = new ContractKey(rev, MakeId(14, 4));
        var n1Mc = new MarketContract(n1Ck, ContractKind.Forward, from, to, exp, null);
        var n2Mc = new MarketContract(n2Ck, ContractKind.Forward, from, to, exp, null);
        var hubSk = new SeriesKey(rev, MakeId(20, 4));
        var b1Sk = new SeriesKey(rev, MakeId(21, 4));
        var n1Sk = new SeriesKey(rev, MakeId(22, 4));
        var b2Sk = new SeriesKey(rev, MakeId(23, 4));
        var n2Sk = new SeriesKey(rev, MakeId(24, 4));

        var hubCurve = new Curve(C("hub"), outQ.Key, R("hub"), R("peak"), new(SettlementKind.Index, R("idx_hub"), null), CurveRule.Direct, [hubCk], [], ObservationRole.TraderMark, R("src"), null);
        var b1Curve = new Curve(C("b1"), basQ.Key, R("l1"), R("peak"), new(SettlementKind.Index, R("idx_b1"), null), CurveRule.Direct, [b1Ck], [], ObservationRole.TraderMark, R("src"), null);
        var n1Curve = new Curve(C("n1"), outQ.Key, R("l1"), R("peak"), new(SettlementKind.Index, R("idx_n1"), null), CurveRule.Add, [n1Ck],
            [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [new(n1Ck, hubCk)]), new(InputSlot.Spread, b1Curve.Key, SourceExpiryRule.RequireLive, [new(n1Ck, b1Ck)])], null, null, null);
        var b2Curve = new Curve(C("b2"), basQ.Key, R("l2"), R("peak"), new(SettlementKind.Index, R("idx_b2"), null), CurveRule.Direct, [b2Ck], [], ObservationRole.TraderMark, R("src"), null);
        var n2Curve = new Curve(C("n2"), outQ.Key, R("l2"), R("peak"), new(SettlementKind.Index, R("idx_n2"), null), CurveRule.Add, [n2Ck],
            [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [new(n2Ck, hubCk)]), new(InputSlot.Spread, b2Curve.Key, SourceExpiryRule.RequireLive, [new(n2Ck, b2Ck)])], null, null, null);

        var model = new CurveModel(rev, refRev, [qty], [outQ, basQ],
            [new(hubCk, ContractKind.Forward, from, to, exp, null), new(b1Ck, ContractKind.Forward, from, to, exp, null), n1Mc, new(b2Ck, ContractKind.Forward, from, to, exp, null), n2Mc],
            [hubCurve, b1Curve, n1Curve, b2Curve, n2Curve], [], [],
            [new(hubSk, hubCk, outQ.Key, null), new(b1Sk, b1Ck, basQ.Key, null), new(n1Sk, n1Ck, outQ.Key, null), new(b2Sk, b2Ck, basQ.Key, null), new(n2Sk, n2Ck, outQ.Key, null)]);
        // hub=90, b1=5 => n1=95 (<= 100); a +10 bump on hub pushes n1 to 105 (> 100 quote max bound!)
        var snapshot = new MarketSnapshot(MakeId(30, 4), rev, at, at, InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [
            new(new(hubSk, InputUse.Variable), new(new(rev.CatalogId, MakeId(31, 4)), hubSk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse("90"))),
            new(new(b1Sk, InputUse.Variable), new(new(rev.CatalogId, MakeId(32, 4)), b1Sk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse("5"))),
            new(new(b2Sk, InputUse.Variable), new(new(rev.CatalogId, MakeId(33, 4)), b2Sk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse("-5")))
        ]);
        var cal = new CalendarDefinition(R("cal"), new(2026, 1, 1), new(2028, 1, 1), 0, [], CalendarDefinition.Implementation);
        var calPolicy = SideCalendarPolicy.UseOne(cal, true, true, true);
        var s1 = new FloatingSide(MakeId(40, 4), PriceSettlementSelection.CurveTarget(R("idx_n1")), outQ, new Quantity(one, qty.Key), from, to,
            [new IndexFixing(R("idx_n1"), outQ.Key, from, to, exp, n1Sk, R("src"), IndexFixing.SupportedImplementation)], exp.AddDays(15), FloatingAveraging.MonthlyIndexPrice,
            [new SwapProjection(new CurveRequest(n1Curve.Key, n1Ck), n1Mc)], FloatingSide.IndexedImplementation, calPolicy);
        var s2 = new FloatingSide(MakeId(41, 4), PriceSettlementSelection.CurveTarget(R("idx_n2")), outQ, new Quantity(one, qty.Key), from, to,
            [new IndexFixing(R("idx_n2"), outQ.Key, from, to, exp, n2Sk, R("src"), IndexFixing.SupportedImplementation)], exp.AddDays(15), FloatingAveraging.MonthlyIndexPrice,
            [new SwapProjection(new CurveRequest(n2Curve.Key, n2Ck), n2Mc)], FloatingSide.IndexedImplementation, calPolicy);
        var swap = new FinancialSwapInstrument(MakeId(42, 4), [new SideMembership(s1, one), new SideMembership(s2, negOne)], FinancialSwapInstrument.Implementation, discounting: false);
        var reqs = ImmutableArray.Create(new CurveRequest(n1Curve.Key, n1Ck), new CurveRequest(n2Curve.Key, n2Ck));
        var ctx = new ResolvedCalculationContext(MakeId(50, 4), "bounds-check", at, at, at, at);
        var exported = model.Compile(snapshot, reqs, false, ctx);
        var plan = ConnectedCurves.Compile(exported.Definitions, reqs.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray(), ctx, new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
        var prepared = RiskEngine.PrepareConnected(ConnectedValuation.Prepare(ConnectedScenario.Base(plan), snapshot),
            reqs.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]),
            [new ValuationPortfolio([swap], [new RiskPosition(MakeId(60, 4), MakeId(61, 4), MakeId(62, 4), swap.Id, new Quantity(ExactDecimal.Parse("10"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd))],
                new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, new ExplicitDiscounting(one, DiscountFactorSource.Undiscounted)))],
            model.Build(snapshot, []));

        var hugeHubBump = new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubCurve.Key, hubCk), PriceUnit.FromQuote(outQ), ExactDecimal.Parse("10"), ConnectedRiskBump.Convention);
        string? disabledCode = null;
        try { _ = RiskEngine.CalculateExactCore(prepared, [hugeHubBump], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, 1, enableCancellationSkipping: false); }
        catch (MarketDataException ex) { disabledCode = ex.Code; }
        Require(disabledCode is not null, "Unaccelerated repricing must reject curve quote-bounds violation.");

        string? enabledCode = null;
        try { _ = RiskEngine.CalculateExactCore(prepared, [hugeHubBump], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, 1, enableCancellationSkipping: true); }
        catch (MarketDataException ex) { enabledCode = ex.Code; }
        Require(enabledCode == disabledCode, $"Cancellation skipping must preserve exact curve validation error '{disabledCode}'; got '{enabledCode ?? "<none>"}'.");
    }

    private sealed record NonlinearSpreadInstrument : SidedInstrument
    {
        private readonly FloatingSide backingSide;
        private readonly CurveRequest reqA;
        private readonly CurveRequest reqB;
        public override ReferenceKey Currency => backingSide.Currency;
        public override Quantity UnitQuantity => backingSide.UnitQuantity;
        public override bool SupportsQuantityScaling => true;

        public NonlinearSpreadInstrument(Guid id, FloatingSide backingSide, CurveRequest reqA, CurveRequest reqB)
            : base(id, [new SideMembership(backingSide, ExactDecimal.Parse("1"))])
        {
            this.backingSide = backingSide;
            this.reqA = reqA;
            this.reqB = reqB;
        }

        public override UnitPricingContract Declare(UnitValuationContext context) =>
            new(Id, "synthetic_nonlinear_spread_v1", [reqA, reqB], UnitQuantity.Specification, Currency) { Time = ValuationTimeDependency.Pinned };

        public override UnitValuation PV(UnitValuationContext context)
        {
            var a = context.Inputs.Price(reqA).Value;
            var b = context.Inputs.Price(reqB).Value;
            // Nonlinear payoff: (a * a - b * b) / 100 — moves whenever hub moves even though a - b is unchanged!
            var val = (a * a - b * b) / ExactDecimal.Parse("100");
            return new UnitValuation(context, ExactMoney.FromMoney(new Money(val, Currency)), UnitQuantity.Specification);
        }
    }

    private static void RequireBitsEqual(double actual, double expected, string label)
    {
        var ab = BitConverter.DoubleToInt64Bits(actual);
        var eb = BitConverter.DoubleToInt64Bits(expected);
        Require(ab == eb, $"{label}: bit mismatch actual={actual:R} (0x{ab:X16}) vs expected={expected:R} (0x{eb:X16}).");
    }

    private static void RequireThrowsCode(Action action, string expectedCode, string label)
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
            throw new Exception($"{label}: expected MarketDataException('{expectedCode}'), got '{ex.Code}' ({ex.Message}).");
        }
        throw new Exception($"{label}: expected MarketDataException('{expectedCode}'), but succeeded.");
    }

    private static void CheckDeterministicCounterRng()
    {
        const ulong seed = 0x9E37_79B9_7F4A_7C15UL;
        Require(DeterministicCounterRng.GeneratorPolicyId == "philox4x32_10_polar_ieee754_v1", "Unexpected generator policy id.");

        // Counter-addressing & order-independence: drawing paths backwards yields bit-identical values
        const int dims = 37; // odd dimension tests odd tail in FillStandardNormals
        var forward = new double[dims];
        var backward = new double[dims];
        DeterministicCounterRng.FillStandardNormals(seed, stream: 0, pathIndex: 42, forward);
        for (var i = dims - 1; i >= 0; i--)
            backward[i] = DeterministicCounterRng.NextStandardNormal(seed, stream: 0, pathIndex: 42, drawIndex: i);
        for (var i = 0; i < dims; i++)
            RequireBitsEqual(forward[i], backward[i], $"FillStandardNormals vs NextStandardNormal[{i}]");

        // Distinct seeds, streams, paths, pairs must be distinct
        var (a0, a1) = DeterministicCounterRng.NextStandardNormalPair(seed, 0, 10, 3);
        var (b0, _) = DeterministicCounterRng.NextStandardNormalPair(seed + 1, 0, 10, 3);
        var (c0, _) = DeterministicCounterRng.NextStandardNormalPair(seed, 1, 10, 3);
        var (d0, _) = DeterministicCounterRng.NextStandardNormalPair(seed, 0, 11, 3);
        var (e0, _) = DeterministicCounterRng.NextStandardNormalPair(seed, 0, 10, 4);
        Require(a0 != a1 && a0 != b0 && a0 != c0 && a0 != d0 && a0 != e0, "Counter RNG outputs must vary across seed/stream/path/pair.");

        // Negative counter refusals
        RequireThrowsCode(() => DeterministicCounterRng.NextStandardNormalPair(seed, 0, -1, 0), "risk_monte_carlo_numeric", "Negative pathIndex");
        RequireThrowsCode(() => DeterministicCounterRng.NextStandardNormalPair(seed, 0, 0, -1), "risk_monte_carlo_numeric", "Negative pairIndex");
        RequireThrowsCode(() => DeterministicCounterRng.NextStandardNormal(seed, 0, 0, -1), "risk_monte_carlo_numeric", "Negative drawIndex");

        // Statistical moments & empirical CDF over 200,000 draws
        const int pairCount = 100_000;
        const int n = pairCount * 2;
        double sum = 0, sum2 = 0, sum3 = 0, sum4 = 0;
        var thresholds = new[] { -2.0, -1.0, 0.0, 1.0, 2.0 };
        var below = new int[thresholds.Length];
        for (var p = 0; p < pairCount; p++)
        {
            var (z0, z1) = DeterministicCounterRng.NextStandardNormalPair(seed, 0, p / 16, p % 16);
            Require(double.IsFinite(z0) && double.IsFinite(z1), "Generated normal must be finite.");
            foreach (var z in new[] { z0, z1 })
            {
                sum += z;
                var z2 = z * z;
                sum2 += z2;
                sum3 += z2 * z;
                sum4 += z2 * z2;
                for (var t = 0; t < thresholds.Length; t++)
                    if (z <= thresholds[t]) below[t]++;
            }
        }
        var mean = sum / n;
        var variance = sum2 / n - mean * mean;
        var skew = (sum3 / n - 3.0 * mean * variance - mean * mean * mean) / Math.Pow(variance, 1.5);
        var excessKurt = (sum4 / n) / (variance * variance) - 3.0;
        Require(Math.Abs(mean) < 0.01, $"Normal sample mean out of bounds: {mean:R}");
        Require(Math.Abs(variance - 1.0) < 0.015, $"Normal sample variance out of bounds: {variance:R}");
        Require(Math.Abs(skew) < 0.03, $"Normal sample skewness out of bounds: {skew:R}");
        Require(Math.Abs(excessKurt) < 0.06, $"Normal excess kurtosis out of bounds: {excessKurt:R}");
        for (var t = 0; t < thresholds.Length; t++)
        {
            var emp = (double)below[t] / n;
            var exact = DeterministicBinary64.NormalCdf(thresholds[t]);
            Require(Math.Abs(emp - exact) < 0.006, $"Empirical CDF at {thresholds[t]} = {emp:F5} vs exact {exact:F5}");
        }
    }

    private static void CheckLowRankPolicyAndValidationRefusals()
    {
        var book0 = MakeId(1, 50);
        var model = new LowRankFactorModel(4, 2, [1.0, 0.0, 0.5, 0.5, 0.2, 0.8, 0.0, 1.0], [0.1, 0.1, 0.1, 0.1], LowRankDriftPolicy.Zero);
        var portfolio = new LowRankMcPortfolio([book0], [new LowRankLinearObligation(0, 1, 0, 10.0)], []);
        var validPolicy = new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 77UL, 16, 0.95, 1);

        // Policy refusals (never silently default)
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { NumericalPolicy = DeterministicBinary64.PolicyId }), "unsupported_numerical_policy", "Wrong policy");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { NumericalPolicy = "" }), "unsupported_numerical_policy", "Empty policy");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { Paths = 1 }), "risk_monte_carlo_policy", "Paths < 2");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { Paths = LowRankFactorMonteCarlo.MaxPathCount + 1 }), "risk_monte_carlo_policy", "Paths > max");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { Confidence = 0.5 }), "risk_monte_carlo_policy", "Confidence <= 0.5");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { Confidence = 1.0 }), "risk_monte_carlo_policy", "Confidence >= 1.0");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { Confidence = double.NaN }), "risk_monte_carlo_policy", "Confidence NaN");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy with { MaxDegreeOfParallelism = 0 }), "risk_policy", "MaxDegreeOfParallelism < 1");

        // Model refusals
        RequireThrowsCode(() => new LowRankFactorModel(0, 2, [], [], LowRankDriftPolicy.Zero), "risk_monte_carlo_model", "F = 0");
        RequireThrowsCode(() => new LowRankFactorModel(4, 0, [], [0, 0, 0, 0], LowRankDriftPolicy.Zero), "risk_monte_carlo_model", "K = 0");
        RequireThrowsCode(() => new LowRankFactorModel(4, 101, new double[404], new double[4], LowRankDriftPolicy.Zero), "risk_monte_carlo_model", "K > 100");
        RequireThrowsCode(() => new LowRankFactorModel(4, 2, [1.0, 2.0], [0, 0, 0, 0], LowRankDriftPolicy.Zero), "risk_monte_carlo_model", "Loadings length mismatch");
        RequireThrowsCode(() => new LowRankFactorModel(4, 2, [double.NaN, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0], LowRankDriftPolicy.Zero), "numeric_overflow", "NaN loading");
        RequireThrowsCode(() => new LowRankFactorModel(4, 2, new double[8], [0.1, -0.1, 0, 0], LowRankDriftPolicy.Zero), "risk_monte_carlo_model", "Negative idio vol");
        RequireThrowsCode(() => new LowRankFactorModel(4, 2, new double[8], new double[4], LowRankDriftPolicy.Zero, [0, 0, 0, 0]), "risk_monte_carlo_model", "Zero drift with drifts array");
        RequireThrowsCode(() => new LowRankFactorModel(4, 2, new double[8], new double[4], LowRankDriftPolicy.Explicit, null), "risk_monte_carlo_model", "Explicit drift with null drifts");

        // Portfolio & option refusals
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, new LowRankMcPortfolio([book0], [], []), validPolicy), "risk_monte_carlo_portfolio", "Empty portfolio");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, new LowRankMcPortfolio([book0, book0], [new(0, 1, 0, 1.0)], []), validPolicy), "risk_monte_carlo_portfolio", "Duplicate book id");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, new LowRankMcPortfolio([book0], [new(0, 4, 0, 1.0)], []), validPolicy), "risk_monte_carlo_portfolio", "Out of range sink");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, new LowRankMcPortfolio([book0], [], [
            new LowRankFtrOption(0, 1, 0, 1.0, 10.0, LowRankOptionModel.Kirk, OptionRight.Put, 50, 40, 5, 0.2, 0.2, 0.5, 0.5, 0.99)
        ]), validPolicy), "unsupported_option_model", "Kirk Put unsupported");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(model, new LowRankMcPortfolio([book0], [], [
            new LowRankFtrOption(0, 1, 0, -1.0, 10.0, LowRankOptionModel.Kirk, OptionRight.Call, 50, 40, 5, 0.2, 0.2, 0.5, 0.5, 0.99)
        ]), validPolicy), "unsupported_option_model", "Kirk negative sign unsupported");

        // Kirk additive shock pushing simulated longPrice <= 0 must explicitly refuse (no silent clamping), identically across 1T and 4T
        var hugeVolModel = new LowRankFactorModel(2, 1, [50.0, 1.0], [0.0, 0.0], LowRankDriftPolicy.Zero);
        var fragileKirk = new LowRankMcPortfolio([book0], [], [
            LowRankFtrOption.Kirk(0, 0, 1, 10.0, 10.0, 8.0, 1.0, 0.25, 0.20, 0.5, 0.5, 0.99)
        ]);
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(hugeVolModel, fragileKirk, validPolicy with { Paths = 64, MaxDegreeOfParallelism = 1 }), "spread_option_inputs", "Kirk non-positive path 1T");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(hugeVolModel, fragileKirk, validPolicy with { Paths = 64, MaxDegreeOfParallelism = 4 }), "spread_option_inputs", "Kirk non-positive path 4T");

        // Cancellation check
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = false;
        try { _ = LowRankFactorMonteCarlo.Run(model, portfolio, validPolicy, cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled, "Cancelled token must throw OperationCanceledException.");
    }

    private static void CheckLowRankLinearAnalyticalOracle()
    {
        // F = 500 > 128 (proving the 128-factor dense cap is lifted!), K = 16, 3 books, explicit drifts + idio vols
        const int F = 500;
        const int K = 16;
        const int B = 3;
        const int P = 40_000;
        var loadings = new double[F * K];
        var idioVols = new double[F];
        var drifts = new double[F];
        var rng = new Random(2026048);
        for (var p = 0; p < F; p++)
        {
            drifts[p] = (rng.NextDouble() - 0.5) * 0.4;
            idioVols[p] = 0.25 + 0.5 * rng.NextDouble();
            for (var k = 0; k < K; k++)
                loadings[p * K + k] = (rng.NextDouble() - 0.5) * (1.5 / Math.Sqrt(k + 1.0));
        }
        var model = new LowRankFactorModel(F, K, loadings, idioVols, LowRankDriftPolicy.Explicit, drifts);

        var books = ImmutableArray.Create(MakeId(10, 51), MakeId(11, 51), MakeId(12, 51));
        var obligations = ImmutableArray.CreateBuilder<LowRankLinearObligation>(600);
        var w = new double[B][];
        for (var b = 0; b < B; b++) w[b] = new double[F];
        for (var i = 0; i < 600; i++)
        {
            var b = i % B;
            var sink = rng.Next(F);
            var src = (sink + 1 + rng.Next(F - 1)) % F;
            var qty = (rng.NextDouble() - 0.45) * 20.0;
            obligations.Add(new LowRankLinearObligation(b, sink, src, qty));
            w[b][sink] += qty;
            w[b][src] -= qty;
        }
        var portfolio = new LowRankMcPortfolio(books, obligations.MoveToImmutable(), []);
        var policy = new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 123456789UL, P, 0.95, MaxDegreeOfParallelism: 2, RetainPathPnls: true);
        var result = LowRankFactorMonteCarlo.Run(model, portfolio, policy);

        Require(result.Receipt.NumericalPolicy == LowRankFactorMonteCarlo.PolicyId, "Receipt policy mismatch.");
        Require(result.Receipt.CurvePoints == F && result.Receipt.Factors == K && result.Receipt.Paths == P, "Receipt dimensions mismatch.");
        Require(result.Work.LinearObligationCount == 600 && result.Work.OptionCount == 0, "Work counters mismatch.");

        // Independent closed-form Gaussian oracle for every book and total portfolio
        double[] wTotal = new double[F];
        for (var p = 0; p < F; p++) wTotal[p] = w[0][p] + w[1][p] + w[2][p];

        void VerifyGaussian(LowRankBookMcResult actual, double[] weights, string label)
        {
            double exactMean = 0.0;
            double exactIdioVar = 0.0;
            for (var p = 0; p < F; p++)
            {
                exactMean += weights[p] * drifts[p];
                var ws = weights[p] * idioVols[p];
                exactIdioVar += ws * ws;
            }
            double exactFactorVar = 0.0;
            for (var k = 0; k < K; k++)
            {
                double fk = 0.0;
                for (var p = 0; p < F; p++) fk += weights[p] * loadings[p * K + k];
                exactFactorVar += fk * fk;
            }
            var exactStd = Math.Sqrt(exactFactorVar + exactIdioVar);
            const double z95 = 1.6448536269514722;
            const double esFactor95 = 2.0627128078997936; // phi(z95) / 0.05
            var exactVar95 = -exactMean + exactStd * z95;
            var exactEs95 = -exactMean + exactStd * esFactor95;

            Require(Math.Abs(actual.MeanPnL - exactMean) < 4.0 * exactStd / Math.Sqrt(P),
                $"{label} mean mismatch: actual={actual.MeanPnL:F4} vs exact={exactMean:F4} (se={exactStd / Math.Sqrt(P):F4})");
            Require(Math.Abs(actual.StdDevPnL - exactStd) / exactStd < 0.025,
                $"{label} std mismatch: actual={actual.StdDevPnL:F4} vs exact={exactStd:F4}");
            Require(Math.Abs(actual.ValueAtRisk - exactVar95) / exactStd < 0.05,
                $"{label} VaR95 mismatch: actual={actual.ValueAtRisk:F4} vs exact={exactVar95:F4}");
            Require(Math.Abs(actual.ExpectedShortfall - exactEs95) / exactStd < 0.06,
                $"{label} ES95 mismatch: actual={actual.ExpectedShortfall:F4} vs exact={exactEs95:F4}");
        }

        for (var b = 0; b < B; b++) VerifyGaussian(result.Books[b], w[b], $"Book {b}");
        VerifyGaussian(result.Portfolio, wTotal, "Portfolio");

        // Euler component allocation must reconcile to portfolio VaR and ES
        var compVarSum = result.Books.Sum(b => b.ComponentValueAtRisk);
        var compEsSum = result.Books.Sum(b => b.ComponentExpectedShortfall);
        Require(Math.Abs(compVarSum - result.Portfolio.ValueAtRisk) < 1e-9 * Math.Max(1.0, Math.Abs(result.Portfolio.ValueAtRisk)),
            $"Component VaR sum {compVarSum:R} != Portfolio VaR {result.Portfolio.ValueAtRisk:R}");
        Require(Math.Abs(compEsSum - result.Portfolio.ExpectedShortfall) < 1e-9 * Math.Max(1.0, Math.Abs(result.Portfolio.ExpectedShortfall)),
            $"Component ES sum {compEsSum:R} != Portfolio ES {result.Portfolio.ExpectedShortfall:R}");

        // Exact path-by-path comparison against full-space O(P*F) oracle when idio = 0
        var zeroIdioModel = new LowRankFactorModel(F, K, loadings, new double[F], LowRankDriftPolicy.Explicit, drifts);
        var exactPathRun = LowRankFactorMonteCarlo.Run(zeroIdioModel, portfolio, policy with { Paths = 64, MaxDegreeOfParallelism = 1, RetainPathPnls = true });
        Span<double> z = stackalloc double[K];
        for (var path = 0; path < 64; path++)
        {
            DeterministicCounterRng.FillStandardNormals(policy.Seed, stream: 0, path, z);
            double fullPortPnl = 0.0;
            for (var p = 0; p < F; p++)
            {
                double dp = drifts[p];
                for (var k = 0; k < K; k++) dp += loadings[p * K + k] * z[k];
                fullPortPnl += wTotal[p] * dp;
            }
            var actualPnl = exactPathRun.Portfolio.PathPnls[path];
            Require(Math.Abs(actualPnl - fullPortPnl) <= 1e-10 * Math.Max(1.0, Math.Abs(fullPortPnl)),
                $"Path {path} linear projection mismatch: actual={actualPnl:R} vs full-space={fullPortPnl:R}");
        }
    }

    private static void CheckLowRankMultiBookIdiosyncraticCancellation()
    {
        // Scenario A: 2 books holding exact offsetting linear obligations on shared nodes with irrational variance (sqrt(2)) and ZERO factor loadings (pure idio)
        var book0 = MakeId(1, 52);
        var book1 = MakeId(2, 52);
        var book2 = MakeId(3, 52);

        // Node 0 has sigma = sqrt(2) so C00 = 100^2 * 2 = 20000 (not a rational square!)
        var pureIdioModel = new LowRankFactorModel(3, 1, [0.0, 0.0, 0.0], [Math.Sqrt(2.0), 3.0, 4.0], LowRankDriftPolicy.Zero);
        var offsetPortfolio = new LowRankMcPortfolio(
            [book0, book1],
            [
                new LowRankLinearObligation(0, 0, 1, 100.0),
                new LowRankLinearObligation(1, 0, 1, -100.0)
            ],
            []);
        var policy = new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 999UL, 2048, 0.95, MaxDegreeOfParallelism: 2, RetainPathPnls: true);
        var offsetRun = LowRankFactorMonteCarlo.Run(pureIdioModel, offsetPortfolio, policy);

        Require(offsetRun.Books[0].StdDevPnL > 200.0, $"Book 0 must carry real idiosyncratic volatility; got {offsetRun.Books[0].StdDevPnL:F4}.");
        Require(offsetRun.Books[1].StdDevPnL > 200.0, $"Book 1 must carry real idiosyncratic volatility; got {offsetRun.Books[1].StdDevPnL:F4}.");
        for (var p = 0; p < 2048; p++)
        {
            RequireBitsEqual(offsetRun.Portfolio.PathPnls[p], 0.0, $"2-book exact offset path {p} must cancel to exact 0.0");
            RequireBitsEqual(offsetRun.Books[0].PathPnls[p], -offsetRun.Books[1].PathPnls[p], $"2-book path {p} opposite signs");
        }
        RequireBitsEqual(offsetRun.Portfolio.StdDevPnL, 0.0, "2-book offset portfolio StdDev");
        RequireBitsEqual(offsetRun.Portfolio.ValueAtRisk, 0.0, "2-book offset portfolio VaR");
        RequireBitsEqual(offsetRun.Portfolio.ExpectedShortfall, 0.0, "2-book offset portfolio ES");

        // Scenario B: 3-book exact offset (+60, +40, -100) across 20 shared nodes + 1 independent unhedged node on Book 2 (qty=25, sigma=4 -> std=100)
        const int Fb = 25;
        var bLoadings = new double[Fb * 2];
        var bIdio = new double[Fb];
        for (var i = 0; i < 20; i++) bIdio[i] = 2.0 + 0.3 * i;
        bIdio[20] = 4.0;
        var bModel = new LowRankFactorModel(Fb, 2, bLoadings, bIdio, LowRankDriftPolicy.Zero);
        var bObs = ImmutableArray.CreateBuilder<LowRankLinearObligation>();
        for (var i = 0; i < 10; i++)
        {
            bObs.Add(new LowRankLinearObligation(0, 2 * i, 2 * i + 1, 60.0));
            bObs.Add(new LowRankLinearObligation(1, 2 * i, 2 * i + 1, 40.0));
            bObs.Add(new LowRankLinearObligation(2, 2 * i, 2 * i + 1, -100.0));
        }
        // Independent outright exposure on node 20 in Book 2: exact portfolio std = 25 * 4 = 100
        bObs.Add(new LowRankLinearObligation(2, 20, -1, 25.0));
        var bRun = LowRankFactorMonteCarlo.Run(bModel, new LowRankMcPortfolio([book0, book1, book2], bObs.ToImmutable(), []),
            policy with { Paths = 20_000 });
        Require(bRun.Books[0].StdDevPnL > 500.0 && bRun.Books[2].StdDevPnL > 900.0, "Individual books must have large shared idio std.");
        Require(Math.Abs(bRun.Portfolio.StdDevPnL - 100.0) < 2.5,
            $"3-book shared offset must leave only the independent node std=100; got {bRun.Portfolio.StdDevPnL:F4}.");

        // Scenario C: Linear obligation hedged by deep-ITM Bachelier FTR option on the SAME nodes with large idiosyncratic vol!
        var hedgeModel = new LowRankFactorModel(2, 1, [0.0, 0.0], [5.0, 5.0], LowRankDriftPolicy.Zero);
        var hedgePortfolio = new LowRankMcPortfolio(
            [book0],
            [new LowRankLinearObligation(0, 0, 1, 10.0)],
            [LowRankFtrOption.Bachelier(0, 0, 1, sign: 1.0, quantity: -10.0, OptionRight.Call,
                baseSinkPrice: 50.0, baseSourcePrice: 40.0, strike: -500.0, normalVolatility: 0.0, yearsToExpiry: 0.0, discountFactor: 1.0)]);
        var hedgeRun = LowRankFactorMonteCarlo.Run(hedgeModel, hedgePortfolio, policy with { Paths = 512, RetainPathPnls = true });
        for (var p = 0; p < 512; p++)
            Require(Math.Abs(hedgeRun.Portfolio.PathPnls[p]) < 1e-11,
                $"Shared option-node idiosyncratic hedge must cancel on path {p}; got {hedgeRun.Portfolio.PathPnls[p]:R}.");
    }

    private static void CheckLowRankNonlinearFtrOptionsOracle()
    {
        // First verify DeterministicBinary64.BachelierOptionPricePrecomputed, BachelierOptionPrice4, and KirkSpreadCallPrice4
        // bit-for-bit match scalar BachelierOptionPrice and KirkSpreadCallPrice across all regimes (including mixed intervals & deep tails)
        var brng = new Random(48123);
        foreach (var right in new[] { OptionRight.Call, OptionRight.Put })
        {
            for (var i = 0; i < 500; i++)
            {
                var k = (brng.NextDouble() - 0.5) * 200.0;
                var vol = i % 50 == 0 ? 0.0 : brng.NextDouble() * 40.0;
                var t = i % 70 == 0 ? 0.0 : brng.NextDouble() * 2.0;
                var df = 0.8 + 0.2 * brng.NextDouble();
                var f0 = (brng.NextDouble() - 0.5) * 400.0;
                var f1 = k + (brng.NextDouble() - 0.5) * 6.0 * Math.Max(1.0, vol * Math.Sqrt(t));
                var f2 = k + (brng.NextDouble() - 0.5) * 18.0 * Math.Max(1.0, vol * Math.Sqrt(t));
                var f3 = (brng.NextDouble() - 0.5) * 400.0;
                var f4 = k + (brng.NextDouble() - 0.5) * 2.0 * Math.Max(1.0, vol * Math.Sqrt(t));
                var f5 = k + (brng.NextDouble() - 0.5) * 8.0 * Math.Max(1.0, vol * Math.Sqrt(t));
                var f6 = k + (brng.NextDouble() - 0.5) * 14.0 * Math.Max(1.0, vol * Math.Sqrt(t));
                var f7 = (brng.NextDouble() - 0.5) * 400.0;
                var fwdsLo = Vector256.Create(f0, f1, f2, f3);
                var fwdsHi = Vector256.Create(f4, f5, f6, f7);
                var simd4 = DeterministicBinary64.BachelierOptionPrice4(right, fwdsLo, k, vol * Math.Sqrt(t), df);
                DeterministicBinary64.BachelierOptionPrice8(right, fwdsLo, fwdsHi, k, vol * Math.Sqrt(t), df, out var simd8Lo, out var simd8Hi);
                for (var l = 0; l < 4; l++)
                {
                    var fl = fwdsLo.GetElement(l);
                    var refLo = DeterministicBinary64.BachelierOptionPrice(right, fl, k, vol, t, df);
                    var preLo = DeterministicBinary64.BachelierOptionPricePrecomputed(right, fl, k, vol * Math.Sqrt(t), df);
                    RequireBitsEqual(preLo, refLo, $"BachelierOptionPricePrecomputed parity i={i} l={l} right={right}");
                    RequireBitsEqual(simd4.GetElement(l), refLo, $"BachelierOptionPrice4 SIMD parity i={i} l={l} right={right}");
                    RequireBitsEqual(simd8Lo.GetElement(l), refLo, $"BachelierOptionPrice8 Lo SIMD parity i={i} l={l} right={right}");
                    var fh = fwdsHi.GetElement(l);
                    var refHi = DeterministicBinary64.BachelierOptionPrice(right, fh, k, vol, t, df);
                    RequireBitsEqual(simd8Hi.GetElement(l), refHi, $"BachelierOptionPrice8 Hi SIMD parity i={i} l={l} right={right}");
                }
            }
        }
        for (var i = 0; i < 500; i++)
        {
            var strike = (brng.NextDouble() - 0.2) * 30.0;
            var lv = 0.05 + 0.5 * brng.NextDouble();
            var sv = 0.05 + 0.5 * brng.NextDouble();
            var corr = (brng.NextDouble() - 0.5) * 1.9;
            var t = 0.05 + 2.0 * brng.NextDouble();
            var df = 0.8 + 0.2 * brng.NextDouble();
            var lpLo = Vector256.Create(40.0 + 80.0 * brng.NextDouble(), 40.0 + 80.0 * brng.NextDouble(), 40.0 + 80.0 * brng.NextDouble(), 40.0 + 80.0 * brng.NextDouble());
            var lpHi = Vector256.Create(40.0 + 80.0 * brng.NextDouble(), 40.0 + 80.0 * brng.NextDouble(), 40.0 + 80.0 * brng.NextDouble(), 40.0 + 80.0 * brng.NextDouble());
            var spLo = Vector256.Create(35.0 + 60.0 * brng.NextDouble(), 35.0 + 60.0 * brng.NextDouble(), 35.0 + 60.0 * brng.NextDouble(), 35.0 + 60.0 * brng.NextDouble());
            var spHi = Vector256.Create(35.0 + 60.0 * brng.NextDouble(), 35.0 + 60.0 * brng.NextDouble(), 35.0 + 60.0 * brng.NextDouble(), 35.0 + 60.0 * brng.NextDouble());
            var simdK4 = DeterministicBinary64.KirkSpreadCallPrice4(lpLo, spLo, strike, lv, sv, corr, t, df);
            DeterministicBinary64.KirkSpreadCallPrice8(lpLo, lpHi, spLo, spHi, strike, lv, sv, corr, t, df, out var simdK8Lo, out var simdK8Hi);
            for (var l = 0; l < 4; l++)
            {
                var refLo = DeterministicBinary64.KirkSpreadCallPrice(lpLo.GetElement(l), spLo.GetElement(l), strike, lv, sv, corr, t, df);
                var refHi = DeterministicBinary64.KirkSpreadCallPrice(lpHi.GetElement(l), spHi.GetElement(l), strike, lv, sv, corr, t, df);
                RequireBitsEqual(simdK4.GetElement(l), refLo, $"KirkSpreadCallPrice4 SIMD parity i={i} l={l}");
                RequireBitsEqual(simdK8Lo.GetElement(l), refLo, $"KirkSpreadCallPrice8 Lo SIMD parity i={i} l={l}");
                RequireBitsEqual(simdK8Hi.GetElement(l), refHi, $"KirkSpreadCallPrice8 Hi SIMD parity i={i} l={l}");
            }
        }

        // Mixed nonlinear FTR option + linear obligation portfolio across 3 books, F = 200, K = 24, P = 257 (tests 8-path SIMD + 1-path tail!)
        const int F = 200;
        const int K = 24;
        const int B = 3;
        const int P = 257;
        var rng = new Random(90210);
        var loadings = new double[F * K];
        var idioVols = new double[F];
        var drifts = new double[F];
        for (var p = 0; p < F; p++)
        {
            drifts[p] = (rng.NextDouble() - 0.5) * 0.1;
            // Make half the option-touched nodes have positive idio vol and half zero
            idioVols[p] = p % 2 == 0 ? 0.15 * (1.0 + rng.NextDouble()) : 0.0;
            for (var k = 0; k < K; k++)
                loadings[p * K + k] = (rng.NextDouble() - 0.5) * 0.35;
        }
        var model = new LowRankFactorModel(F, K, loadings, idioVols, LowRankDriftPolicy.Explicit, drifts);
        var books = ImmutableArray.Create(MakeId(1, 53), MakeId(2, 53), MakeId(3, 53));

        // Linear obligations strictly on nodes [0..39] (which overlap option nodes so full path-by-path brute-force oracle matches!)
        var obs = ImmutableArray.CreateBuilder<LowRankLinearObligation>();
        var opts = ImmutableArray.CreateBuilder<LowRankFtrOption>();
        for (var i = 0; i < 12; i++)
            obs.Add(new LowRankLinearObligation(i % B, i * 2, i * 2 + 1, (i % 2 == 0 ? 1.0 : -1.0) * (5.0 + i)));

        // Bachelier options: calls & puts, negative spreads, negative/positive strikes, sign=+1/-1, zero-vol intrinsic, deep OTM/ITM
        for (var j = 0; j < 18; j++)
        {
            var sink = (j * 2) % 30;
            var src = (j * 2 + 1) % 30;
            var sign = j % 3 == 0 ? -1.0 : 1.0;
            var right = j % 2 == 0 ? OptionRight.Call : OptionRight.Put;
            var qty = (j % 4 == 0 ? -1.0 : 1.0) * (2.0 + 0.5 * j);
            var baseSink = 35.0 + (j - 9) * 3.0; // produces negative spreads too!
            var baseSrc = 42.0 + (j % 5) * 2.0;
            var strike = (j - 8) * 2.5;
            var vol = j == 5 ? 0.0 : 4.0 + 0.8 * (j % 7);
            var yrs = j == 6 ? 0.0 : 0.25 + 0.1 * (j % 5);
            opts.Add(LowRankFtrOption.Bachelier(j % B, sink, src, sign, qty, right, baseSink, baseSrc, strike, vol, yrs, 0.985));
        }

        // Kirk spread call options (positive prices, non-zero correlation, interleaved after Bachelier!)
        for (var j = 0; j < 8; j++)
        {
            var sink = 30 + j * 2;
            var src = 30 + j * 2 + 1;
            var qty = (j % 3 == 0 ? -1.0 : 1.0) * (3.0 + j);
            opts.Add(LowRankFtrOption.Kirk(j % B, sink, src, qty, baseSinkPrice: 80.0 + 2.0 * j, baseSourcePrice: 55.0 + j,
                strike: 5.0 + j, longVolatility: 0.28, shortVolatility: 0.22, correlation: 0.65 - 0.1 * (j % 4), yearsToExpiry: 0.5, discountFactor: 0.98));
        }

        // Note: all linear obligations touch nodes 0..23, and options touch nodes 0..45 (so EVERY active linear node with idio > 0 is inside optIdioNodes!)
        var portfolio = new LowRankMcPortfolio(books, obs.ToImmutable(), opts.ToImmutable());
        var policy = new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 777777UL, P, 0.95, MaxDegreeOfParallelism: 2, RetainPathPnls: true);
        var actual = LowRankFactorMonteCarlo.Run(model, portfolio, policy);

        Require(actual.Work.BachelierOptionCount == 18 && actual.Work.KirkOptionCount == 8, "Option counts mismatch.");
        Require(actual.Work.OptionPathEvaluations == (long)(18 + 8) * P, "OptionPathEvaluations mismatch.");

        // Independent brute-force scalar pathwise oracle using exact full node deltas
        Span<double> z = stackalloc double[K];
        var refBookPnls = new double[B][];
        for (var b = 0; b < B; b++) refBookPnls[b] = new double[P];
        var refPortPnls = new double[P];
        var baseOptPrices = new double[portfolio.Options.Length];
        for (var j = 0; j < portfolio.Options.Length; j++)
        {
            var o = portfolio.Options[j];
            baseOptPrices[j] = o.Model == LowRankOptionModel.Bachelier
                ? DeterministicBinary64.BachelierOptionPrice(o.Right, o.Sign * (o.BaseSinkPrice - o.BaseSourcePrice), o.Strike, o.Volatility, o.YearsToExpiry, o.DiscountFactor)
                : DeterministicBinary64.KirkSpreadCallPrice(o.BaseSinkPrice, o.BaseSourcePrice, o.Strike, o.Volatility, o.ShortVolatility, o.Correlation, o.YearsToExpiry, o.DiscountFactor);
        }

        var dLmp = new double[F];
        for (var path = 0; path < P; path++)
        {
            DeterministicCounterRng.FillStandardNormals(policy.Seed, stream: 0, path, z);
            for (var node = 0; node < F; node++)
            {
                double delta = drifts[node];
                for (var k = 0; k < K; k++) delta += loadings[node * K + k] * z[k];
                if (idioVols[node] > 0.0)
                    delta += idioVols[node] * DeterministicCounterRng.NextStandardNormal(policy.Seed, stream: 2, path, node);
                dLmp[node] = delta;
            }
            var bSum = new double[B];
            foreach (var ob in portfolio.LinearObligations)
            {
                var spreadMove = dLmp[ob.SinkPointIndex] - (ob.SourcePointIndex >= 0 ? dLmp[ob.SourcePointIndex] : 0.0);
                bSum[ob.BookIndex] += ob.DiscountedQuantity * spreadMove;
            }
            for (var j = 0; j < portfolio.Options.Length; j++)
            {
                var o = portfolio.Options[j];
                double simPrice;
                if (o.Model == LowRankOptionModel.Bachelier)
                {
                    var s = o.Sign * ((o.BaseSinkPrice + dLmp[o.SinkPointIndex]) - (o.BaseSourcePrice + dLmp[o.SourcePointIndex]));
                    simPrice = DeterministicBinary64.BachelierOptionPrice(o.Right, s, o.Strike, o.Volatility, o.YearsToExpiry, o.DiscountFactor);
                }
                else
                {
                    simPrice = DeterministicBinary64.KirkSpreadCallPrice(
                        o.BaseSinkPrice + dLmp[o.SinkPointIndex],
                        o.BaseSourcePrice + dLmp[o.SourcePointIndex],
                        o.Strike, o.Volatility, o.ShortVolatility, o.Correlation, o.YearsToExpiry, o.DiscountFactor);
                }
                bSum[o.BookIndex] += o.Quantity * (simPrice - baseOptPrices[j]);
            }
            double portTotal = 0.0;
            for (var b = 0; b < B; b++)
            {
                refBookPnls[b][path] = bSum[b];
                portTotal += bSum[b];
                var diff = Math.Abs(actual.Books[b].PathPnls[path] - bSum[b]);
                Require(diff <= 1e-10 * Math.Max(1.0, Math.Abs(bSum[b])),
                    $"Book {b} path {path} nonlinear oracle mismatch: actual={actual.Books[b].PathPnls[path]:R} vs ref={bSum[b]:R}");
            }
            refPortPnls[path] = portTotal;
            var pDiff = Math.Abs(actual.Portfolio.PathPnls[path] - portTotal);
            Require(pDiff <= 1e-10 * Math.Max(1.0, Math.Abs(portTotal)),
                $"Portfolio path {path} nonlinear oracle mismatch: actual={actual.Portfolio.PathPnls[path]:R} vs ref={portTotal:R}");
        }

        // Independent VaR/ES check on sorted losses
        var refLosses = refPortPnls.Select(v => -v).Order().ToArray();
        var rank = (int)Math.Ceiling(0.95m * P);
        var refVar = refLosses[rank - 1];
        var tailMass = P * (1.0 - 0.95);
        var above = refLosses.Count(l => l > refVar);
        var ties = refLosses.Count(l => l == refVar);
        var rem = Math.Max(0.0, tailMass - above);
        var refEs = refLosses.Sum(l => (l > refVar ? 1.0 : l == refVar ? rem / ties : 0.0) * l / tailMass);
        Require(Math.Abs(actual.Portfolio.ValueAtRisk - refVar) <= 1e-10 * Math.Max(1.0, Math.Abs(refVar)),
            $"Nonlinear portfolio VaR mismatch: actual={actual.Portfolio.ValueAtRisk:R} vs ref={refVar:R}");
        Require(Math.Abs(actual.Portfolio.ExpectedShortfall - refEs) <= 1e-10 * Math.Max(1.0, Math.Abs(refEs)),
            $"Nonlinear portfolio ES mismatch: actual={actual.Portfolio.ExpectedShortfall:R} vs ref={refEs:R}");
    }

    private static void CheckLowRankThreadDeterminismAcrossK()
    {
        var books = ImmutableArray.Create(MakeId(1, 54), MakeId(2, 54), MakeId(3, 54), MakeId(4, 54));
        var rng = new Random(54321);
        foreach (var K in new[] { 16, 32, 64, 100 })
        {
            const int F = 256;
            var loadings = new double[F * K];
            var idio = new double[F];
            var drifts = new double[F];
            for (var p = 0; p < F; p++)
            {
                drifts[p] = (rng.NextDouble() - 0.5) * 0.05;
                idio[p] = 0.2 * rng.NextDouble();
                for (var k = 0; k < K; k++)
                    loadings[p * K + k] = (rng.NextDouble() - 0.5) * 0.25;
            }
            var model = new LowRankFactorModel(F, K, loadings, idio, LowRankDriftPolicy.Explicit, drifts);
            var obs = ImmutableArray.CreateBuilder<LowRankLinearObligation>(120);
            for (var i = 0; i < 120; i++)
                obs.Add(new LowRankLinearObligation(i % 4, rng.Next(F), rng.Next(F), (rng.NextDouble() - 0.5) * 30.0));
            var opts = ImmutableArray.CreateBuilder<LowRankFtrOption>(36);
            for (var j = 0; j < 28; j++)
            {
                var sink = rng.Next(F);
                var src = (sink + 1 + rng.Next(F - 1)) % F;
                opts.Add(LowRankFtrOption.Bachelier(j % 4, sink, src, j % 2 == 0 ? 1.0 : -1.0, 5.0 + j,
                    j % 2 == 0 ? OptionRight.Call : OptionRight.Put, 45.0, 42.0, 2.0, 5.0, 0.5, 0.99));
            }
            for (var j = 0; j < 8; j++)
            {
                var sink = rng.Next(F);
                var src = (sink + 1 + rng.Next(F - 1)) % F;
                opts.Add(LowRankFtrOption.Kirk(j % 4, sink, src, 4.0 + j, 90.0, 60.0, 5.0, 0.25, 0.20, 0.6, 0.5, 0.99));
            }
            var portfolio = new LowRankMcPortfolio(books, obs.MoveToImmutable(), opts.MoveToImmutable());

            // Non-multiple-of-8 path count exercises full 8-path SIMD blocks + scalar tail!
            var paths = K == 100 ? 259 : 1003;
            var baseline = LowRankFactorMonteCarlo.Run(model, portfolio,
                new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 20261207UL + (ulong)K, paths, 0.95, MaxDegreeOfParallelism: 1, RetainPathPnls: true));
            foreach (var threads in new[] { 2, 4, 8 })
            {
                var candidate = LowRankFactorMonteCarlo.Run(model, portfolio,
                    new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 20261207UL + (ulong)K, paths, 0.95, MaxDegreeOfParallelism: threads, RetainPathPnls: true));
                AssertBitIdenticalMcRun(candidate, baseline, $"K={K} {threads}T vs 1T");
            }
        }
    }

    private static void AssertBitIdenticalMcRun(LowRankMcRunResult actual, LowRankMcRunResult expected, string label)
    {
        void CheckBook(LowRankBookMcResult a, LowRankBookMcResult e, string bl)
        {
            Require(a.BookId == e.BookId, $"{bl}: BookId mismatch.");
            RequireBitsEqual(a.BaseOptionPv, e.BaseOptionPv, $"{bl}.BaseOptionPv");
            RequireBitsEqual(a.MeanPnL, e.MeanPnL, $"{bl}.MeanPnL");
            RequireBitsEqual(a.StdDevPnL, e.StdDevPnL, $"{bl}.StdDevPnL");
            RequireBitsEqual(a.ValueAtRisk, e.ValueAtRisk, $"{bl}.ValueAtRisk");
            RequireBitsEqual(a.ExpectedShortfall, e.ExpectedShortfall, $"{bl}.ExpectedShortfall");
            RequireBitsEqual(a.ComponentValueAtRisk, e.ComponentValueAtRisk, $"{bl}.ComponentValueAtRisk");
            RequireBitsEqual(a.ComponentExpectedShortfall, e.ComponentExpectedShortfall, $"{bl}.ComponentExpectedShortfall");
            RequireBitsEqual(a.MinPnL, e.MinPnL, $"{bl}.MinPnL");
            RequireBitsEqual(a.MaxPnL, e.MaxPnL, $"{bl}.MaxPnL");
            Require(a.PathPnls.Length == e.PathPnls.Length, $"{bl}: PathPnls length mismatch.");
            for (var p = 0; p < a.PathPnls.Length; p++)
                RequireBitsEqual(a.PathPnls[p], e.PathPnls[p], $"{bl}.PathPnls[{p}]");
        }
        CheckBook(actual.Portfolio, expected.Portfolio, $"{label} Portfolio");
        Require(actual.Books.Length == expected.Books.Length, $"{label}: Books count mismatch.");
        for (var b = 0; b < actual.Books.Length; b++)
            CheckBook(actual.Books[b], expected.Books[b], $"{label} Book[{b}]");
    }

    private static void CheckMultiScalePivotedCholeskyAndScaling()
    {
        var book0 = MakeId(1, 55);
        var book1 = MakeId(2, 55);
        var book2 = MakeId(3, 55);
        var policy = new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 55555UL, 20_000, 0.95, MaxDegreeOfParallelism: 2, RetainPathPnls: false);

        // 1) Exact 3-book multi-scale strictly positive-semidefinite/rank-2 test (H1):
        //    Book0: w0=1e7, w1=0; Book1: w0=1e7, w1=0.5; Book2: w0=0, w1=1e7; sigma0=sigma1=1
        var msModel = new LowRankFactorModel(2, 1, [0.0, 0.0], [1.0, 1.0], LowRankDriftPolicy.Zero);
        var ms3Portfolio = new LowRankMcPortfolio(
            [book0, book1, book2],
            [
                new LowRankLinearObligation(0, 0, -1, 1e7),
                new LowRankLinearObligation(1, 0, -1, 1e7),
                new LowRankLinearObligation(1, 1, -1, 0.5),
                new LowRankLinearObligation(2, 1, -1, 1e7)
            ],
            []);
        var ms3Run1T = LowRankFactorMonteCarlo.Run(msModel, ms3Portfolio, policy with { MaxDegreeOfParallelism = 1, Paths = 4096, RetainPathPnls = true });
        var ms3Run4T = LowRankFactorMonteCarlo.Run(msModel, ms3Portfolio, policy with { MaxDegreeOfParallelism = 4, Paths = 4096, RetainPathPnls = true });
        AssertBitIdenticalMcRun(ms3Run4T, ms3Run1T, "3-book multi-scale 4T vs 1T");
        // Book0 + Book1 - Book2 has exact variance = (2e7)^2 + (0.5 - 1e7)^2; verify Book1 - Book0 has exact std = 0.5!
        var diffSumSq = 0.0;
        var diffSum = 0.0;
        for (var p = 0; p < 4096; p++)
        {
            var d = ms3Run1T.Books[1].PathPnls[p] - ms3Run1T.Books[0].PathPnls[p];
            diffSum += d;
            diffSumSq += d * d;
        }
        var diffMean = diffSum / 4096;
        var diffStd = Math.Sqrt(diffSumSq / 4095 - (4096.0 / 4095.0) * diffMean * diffMean);
        Require(Math.Abs(diffStd - 0.5) < 0.03, $"3-book multi-scale (Book1 - Book0) std must remain ~0.5; got {diffStd:F4}.");

        // 2) Exact 2-book multi-scale subset proving Book1's residual std=0.5 is NEVER silently dropped!
        //    Book0: w0=-1e7, w1=0; Book1: w0=+1e7, w1=0.5 => Portfolio net = (0, 0.5), exact std = 0.5
        var ms2Portfolio = new LowRankMcPortfolio(
            [book0, book1],
            [
                new LowRankLinearObligation(0, 0, -1, -1e7),
                new LowRankLinearObligation(1, 0, -1, 1e7),
                new LowRankLinearObligation(1, 1, -1, 0.5)
            ],
            []);
        var ms2Run = LowRankFactorMonteCarlo.Run(msModel, ms2Portfolio, policy);
        Require(Math.Abs(ms2Run.Portfolio.StdDevPnL - 0.5) < 0.02,
            $"2-book multi-scale subset must preserve residual std=0.5 (never zeroed); got {ms2Run.Portfolio.StdDevPnL:F6}.");

        // 3) Extreme scaling: sigma = 1e-180, w = 1e180 AND sigma = 1e180, w = 1e-180 => (w*sigma) == 1.0, exact std == 1.0
        var tinySigmaModel = new LowRankFactorModel(1, 1, [0.0], [1e-180], LowRankDriftPolicy.Zero);
        var tinySigmaRun = LowRankFactorMonteCarlo.Run(tinySigmaModel,
            new LowRankMcPortfolio([book0], [new LowRankLinearObligation(0, 0, -1, 1e180)], []), policy);
        Require(Math.Abs(tinySigmaRun.Portfolio.StdDevPnL - 1.0) < 0.03,
            $"sigma=1e-180, w=1e180 must avoid premature sigma^2 underflow (std~1.0); got {tinySigmaRun.Portfolio.StdDevPnL:R}.");

        var hugeSigmaModel = new LowRankFactorModel(1, 1, [0.0], [1e180], LowRankDriftPolicy.Zero);
        var hugeSigmaRun = LowRankFactorMonteCarlo.Run(hugeSigmaModel,
            new LowRankMcPortfolio([book0], [new LowRankLinearObligation(0, 0, -1, 1e-180)], []), policy);
        Require(Math.Abs(hugeSigmaRun.Portfolio.StdDevPnL - 1.0) < 0.03,
            $"sigma=1e180, w=1e-180 must avoid premature sigma^2 overflow (std~1.0); got {hugeSigmaRun.Portfolio.StdDevPnL:R}.");

        // 4) Small-scale portfolio (C00 = 1e-20, std = 1e-10) verified under per-entry reconstruction tolerance
        var smallScaleModel = new LowRankFactorModel(1, 1, [0.0], [1e-10], LowRankDriftPolicy.Zero);
        var smallScaleRun = LowRankFactorMonteCarlo.Run(smallScaleModel,
            new LowRankMcPortfolio([book0], [new LowRankLinearObligation(0, 0, -1, 1.0)], []), policy);
        Require(Math.Abs(smallScaleRun.Portfolio.StdDevPnL - 1e-10) < 3e-12,
            $"Small-scale portfolio std must be ~1e-10; got {smallScaleRun.Portfolio.StdDevPnL:R}.");
    }

    private static void CheckBachelierSimdAndPrecomputedValidation()
    {
        var fwdsLo = Vector256.Create(10.0, 12.0, 8.0, 15.0);
        var fwdsHi = Vector256.Create(9.0, 11.0, 13.0, 14.0);

        void AssertAllThreeThrow(OptionRight right, double strike, double stdDev, double discount, string expectedCode, string label)
        {
            RequireThrowsCode(() => _ = DeterministicBinary64.BachelierOptionPricePrecomputed(right, 10.0, strike, stdDev, discount),
                expectedCode, $"Precomputed {label}");
            RequireThrowsCode(() => _ = DeterministicBinary64.BachelierOptionPrice4(right, fwdsLo, strike, stdDev, discount),
                expectedCode, $"SIMD4 {label}");
            RequireThrowsCode(() => DeterministicBinary64.BachelierOptionPrice8(right, fwdsLo, fwdsHi, strike, stdDev, discount, out _, out _),
                expectedCode, $"SIMD8 {label}");
        }

        AssertAllThreeThrow(OptionRight.Call, 10.0, 5.0, -1.0, "option_inputs", "discount = -1");
        AssertAllThreeThrow(OptionRight.Call, 10.0, 5.0, 0.0, "option_inputs", "discount = 0");
        AssertAllThreeThrow(OptionRight.Put, 10.0, -5.0, 0.99, "option_inputs", "stdDev = -5");
        AssertAllThreeThrow((OptionRight)99, 10.0, 5.0, 0.99, "option_inputs", "invalid OptionRight");
        AssertAllThreeThrow(OptionRight.Call, 10.0, double.NaN, 0.99, "numeric_overflow", "stdDev = NaN");
        AssertAllThreeThrow(OptionRight.Call, 10.0, 5.0, double.NaN, "numeric_overflow", "discount = NaN");
        AssertAllThreeThrow(OptionRight.Call, double.PositiveInfinity, 5.0, 0.99, "numeric_overflow", "strike = +Inf");
    }

    private static void CheckDepth1LayeredCancellationGraphWorkParity()
    {
        // Build two fresh identical PreparedConnectedRisk instances with a depth-1 WithShifts stress layer
        // (shifting basis_1 while leaving hub and basis_2 unaffected on the depth-1 layer), then run
        // CalculateExactCore with cancellation skipping ON vs OFF and verify exact GraphWork & rational parity!
        ConnectedGroupedRiskRun RunLayered(bool enableSkip, int threads)
        {
            var rev = new DefinitionRevision(MakeId(1, 56), MakeId(2, 56));
            var refRev = new ReferenceRevision(MakeId(3, 56), MakeId(4, 56));
            ReferenceKey R(string c) => new(refRev, c);
            CurveKey C(string c) => new(rev, c);
            var one = ExactDecimal.Parse("1");
            var negOne = ExactDecimal.Parse("-1");
            var at = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
            var from = new DateOnly(2026, 3, 1);
            var to = new DateOnly(2026, 4, 1);
            var exp = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
            var payAt = exp.AddDays(15);
            var usd = R("USD");
            var qty = new QuantitySpecification(R("MWh"), R("power"), R("energy"), R("MWh"), R("energy"));
            var outQ = new QuoteSpecification(R("outright"), QuoteKind.Outright, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));
            var basQ = new QuoteSpecification(R("basis"), QuoteKind.Basis, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));

            var nextId = 100;
            var contracts = new List<MarketContract>();
            var series = new List<MarketSeries>();
            var curves = new List<Curve>();
            var selections = new List<SelectedObservation>();

            var hubCk = new ContractKey(rev, MakeId(nextId++, 56));
            var hubMc = new MarketContract(hubCk, ContractKind.Forward, from, to, exp, null);
            var hubSk = new SeriesKey(rev, MakeId(nextId++, 56));
            contracts.Add(hubMc);
            series.Add(new MarketSeries(hubSk, hubCk, outQ.Key, null));
            selections.Add(new SelectedObservation(new InputKey(hubSk, InputUse.Variable),
                new MarketObservation(new(rev.CatalogId, MakeId(nextId++, 56)), hubSk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse("50"))));
            var hubCurve = new Curve(C("hub"), outQ.Key, R("hub"), R("peak"), new(SettlementKind.Index, R("idx_hub"), null), CurveRule.Direct, [hubCk], [], ObservationRole.TraderMark, R("src"), null);
            curves.Add(hubCurve);

            var nodeCurves = new CurveKey[3];
            var nodeCks = new ContractKey[3];
            var nodeMcs = new MarketContract[3];
            var nodeSks = new SeriesKey[3];
            for (var i = 0; i < 3; i++)
            {
                var bCk = new ContractKey(rev, MakeId(nextId++, 56));
                var oCk = new ContractKey(rev, MakeId(nextId++, 56));
                var oMc = new MarketContract(oCk, ContractKind.Forward, from, to, exp, null);
                contracts.Add(new MarketContract(bCk, ContractKind.Forward, from, to, exp, null));
                contracts.Add(oMc);
                var bSk = new SeriesKey(rev, MakeId(nextId++, 56));
                var oSk = new SeriesKey(rev, MakeId(nextId++, 56));
                series.Add(new MarketSeries(bSk, bCk, basQ.Key, null));
                series.Add(new MarketSeries(oSk, oCk, outQ.Key, null));
                selections.Add(new SelectedObservation(new InputKey(bSk, InputUse.Variable),
                    new MarketObservation(new(rev.CatalogId, MakeId(nextId++, 56)), bSk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse((i + 1).ToString(CultureInfo.InvariantCulture)))));
                var bCurveKey = C($"basis_{i + 1}");
                var nCurveKey = C($"node_{i + 1}");
                nodeCurves[i] = nCurveKey; nodeCks[i] = oCk; nodeMcs[i] = oMc; nodeSks[i] = oSk;
                curves.Add(new Curve(bCurveKey, basQ.Key, R($"loc_{i + 1}"), R("peak"), new(SettlementKind.Index, R($"idx_b{i + 1}"), null), CurveRule.Direct, [bCk], [], ObservationRole.TraderMark, R("src"), null));
                curves.Add(new Curve(nCurveKey, outQ.Key, R($"loc_{i + 1}"), R("peak"), new(SettlementKind.Index, R($"idx_n{i + 1}"), null), CurveRule.Add, [oCk],
                    [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [new(oCk, hubCk)]), new(InputSlot.Spread, bCurveKey, SourceExpiryRule.RequireLive, [new(oCk, bCk)])], null, null, null));
            }

            var model = new CurveModel(rev, refRev, [qty], [outQ, basQ], contracts, curves, [], [], series);
            var snapshot = new MarketSnapshot(MakeId(90, 56), rev, at, at, InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [.. selections]);
            var cal = new CalendarDefinition(R("cal"), new(2026, 1, 1), new(2028, 1, 1), 0, [], CalendarDefinition.Implementation);
            var calPolicy = SideCalendarPolicy.UseOne(cal, true, true, true);

            FloatingSide MakeSide(int id, int idx, UnitPrice? spread = null) =>
                new(MakeId(id, 56), PriceSettlementSelection.CurveTarget(R($"idx_n{idx + 1}")), outQ, new Quantity(one, qty.Key),
                    from, to,
                    [new IndexFixing(R($"idx_n{idx + 1}"), outQ.Key, from, to, exp, nodeSks[idx], R("src"), IndexFixing.SupportedImplementation)],
                    payAt, FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(new CurveRequest(nodeCurves[idx], nodeCks[idx]), nodeMcs[idx])],
                    FloatingSide.IndexedImplementation, calPolicy, spread: spread);

            var s1 = MakeSide(1, 0, new UnitPrice(ExactDecimal.Parse("0.40"), PriceUnit.FromQuote(outQ)));
            var s2 = MakeSide(2, 1);
            var s3 = MakeSide(3, 2);
            var swap12 = new FinancialSwapInstrument(MakeId(10, 56), [new SideMembership(s1, one), new SideMembership(s2, negOne)], FinancialSwapInstrument.Implementation, discounting: false);
            var swap23 = new FinancialSwapInstrument(MakeId(11, 56), [new SideMembership(s2, one), new SideMembership(s3, negOne)], FinancialSwapInstrument.Implementation, discounting: false);
            var book = MakeId(100, 56);
            var positions = ImmutableArray.Create(
                new RiskPosition(MakeId(20, 56), MakeId(21, 56), book, swap12.Id, new Quantity(ExactDecimal.Parse("10"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)),
                new RiskPosition(MakeId(22, 56), MakeId(23, 56), book, swap23.Id, new Quantity(ExactDecimal.Parse("15"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)));
            var setup = new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, new ExplicitDiscounting(one, DiscountFactorSource.Undiscounted));
            var portfolio = new ValuationPortfolio([swap12, swap23], positions, setup);

            var reqs = ImmutableArray.Create(
                new CurveRequest(nodeCurves[0], nodeCks[0]),
                new CurveRequest(nodeCurves[1], nodeCks[1]),
                new CurveRequest(nodeCurves[2], nodeCks[2]));
            var ctx = new ResolvedCalculationContext(MakeId(99, 56), "layered-skip", at, at, at, at);
            var exported = model.Compile(snapshot, reqs, false, ctx);
            var plan = ConnectedCurves.Compile(exported.Definitions, reqs.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray(), ctx,
                new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
            var prepared = RiskEngine.PrepareConnected(ConnectedValuation.Prepare(ConnectedScenario.Base(plan), snapshot),
                reqs.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]), [portfolio], model.Build(snapshot, []));

            // Create depth-1 layered base scenario by shifting basis_1 (leaving hub, node_2, node_3 untouched on layer 1)
            var b1Factor = prepared.Factors.First(f => f.Curves.Contains(C("basis_1")));
            var stressed = RiskEngine.WithShifts(prepared, [
                new CurveShift(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(b1Factor.Curves[0], b1Factor.Contract),
                    b1Factor.Unit, ExactDecimal.Parse("1.50"), CurveShift.ParentAdditive)
            ]);

            var hubBump = new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubCurve.Key, hubCk), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention);
            var b2Factor = prepared.Factors.First(f => f.Curves.Contains(C("basis_2")));
            var b2Bump = new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(b2Factor.Curves[0], b2Factor.Contract), b2Factor.Unit, ExactDecimal.Parse("0.25"), ConnectedRiskBump.Convention);

            return RiskEngine.CalculateExactCore(stressed, [hubBump, b2Bump], [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, threads, enableCancellationSkipping: enableSkip);
        }

        var runOn1 = RunLayered(enableSkip: true, threads: 1);
        var runOn4 = RunLayered(enableSkip: true, threads: 4);
        var runOff1 = RunLayered(enableSkip: false, threads: 1);

        Require(runOn1.Work.SkippedCancellations == 4, $"Expected 4 skipped cancellations on depth-1 layered hub bump (2 swaps x up/down); got {runOn1.Work.SkippedCancellations}.");
        Require(runOff1.Work.SkippedCancellations == 0, "Disabled skipping must report 0 skipped cancellations.");
        // Exact GraphWork equality confirms TryQualifyLinearSpreadCancellation and TrySkipCancelledScope add ZERO ReusedReads on depth >= 1 layered base scenarios!
        Require(runOn1.GraphWork == runOff1.GraphWork,
            $"Depth-1 layered GraphWork mismatch: skipOn={runOn1.GraphWork} vs skipOff={runOff1.GraphWork}.");
        Require(runOn4.GraphWork == runOff1.GraphWork,
            $"Depth-1 layered 4T GraphWork mismatch: skipOn4T={runOn4.GraphWork} vs skipOff={runOff1.GraphWork}.");
        AssertExactRunParity(runOn1, runOff1, "Depth-1 layered skipOn 1T vs skipOff");
        AssertExactRunParity(runOn4, runOff1, "Depth-1 layered skipOn 4T vs skipOff");
    }

    private static void CheckHardeningNormalizationsDualFaultAndScaleSafeStdDev()
    {
        var book0 = MakeId(1, 57);
        var basePolicy = new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 5757UL, 16, 0.95, MaxDegreeOfParallelism: 1, RetainPathPnls: false);

        // L1: Short deep-OTM option (Quantity = -10, basePrice = 0) must normalize BaseOptionPv to canonical +0.0 (not -0.0)
        var flatModel = new LowRankFactorModel(2, 1, [0.0, 0.0], [0.0, 0.0], LowRankDriftPolicy.Zero);
        var shortOtmPortfolio = new LowRankMcPortfolio([book0], [], [
            LowRankFtrOption.Bachelier(0, 0, 1, sign: 1.0, quantity: -10.0, OptionRight.Call,
                baseSinkPrice: 10.0, baseSourcePrice: 50.0, strike: 100.0, normalVolatility: 0.0, yearsToExpiry: 0.0, discountFactor: 0.99)
        ]);
        var shortOtmRun = LowRankFactorMonteCarlo.Run(flatModel, shortOtmPortfolio, basePolicy);
        RequireBitsEqual(shortOtmRun.Books[0].BaseOptionPv, 0.0, "L1 Book BaseOptionPv must be +0.0");
        RequireBitsEqual(shortOtmRun.Portfolio.BaseOptionPv, 0.0, "L1 Portfolio BaseOptionPv must be +0.0");

        // L2: Dual-fault 8-path Kirk block where an earlier lane overflows Quantity * (simPrice - BasePrice) (numeric_overflow)
        //     and a later lane pushes simulated longPrice <= 0 (spread_option_inputs).
        //     Pick a seed where path 0 has z0 > 0 (positive shift -> huge finite simPrice, Quantity=1e308 overflows PnL)
        //     and some path in 1..7 has z0 < -1 (huge negative shift -> longPrice <= 0 throws spread_option_inputs)!
        ulong dualSeed = 0;
        var foundSeed = false;
        for (ulong s = 1; s < 10_000; s++)
        {
            var z0 = DeterministicCounterRng.NextStandardNormal(s, 0, 0, 0);
            if (z0 <= 0.5) continue;
            var hasNegLater = false;
            for (var p = 1; p < 8; p++)
            {
                if (DeterministicCounterRng.NextStandardNormal(s, 0, p, 0) < -1.0)
                {
                    hasNegLater = true;
                    break;
                }
            }
            if (hasNegLater) { dualSeed = s; foundSeed = true; break; }
        }
        Require(foundSeed, "Failed to find deterministic dual-fault seed.");
        // Deep-OTM base Kirk call (basePrice ~ 0, so Quantity = 1e308 has finite base PV),
        // path 0 (z0 > 0.5) pushes longP > 30 so Quantity*(simPrice - basePrice) overflows to +Inf (numeric_overflow),
        // while a later lane (z < -1.0) pushes longP <= 0 (spread_option_inputs).
        var dualModel = new LowRankFactorModel(2, 1, [30.0, 0.0], [0.0, 0.0], LowRankDriftPolicy.Zero);
        var dualKirkPortfolio = new LowRankMcPortfolio([book0], [], [
            LowRankFtrOption.Kirk(0, 0, 1, quantity: 1e308, baseSinkPrice: 15.0, baseSourcePrice: 10.0, strike: 15.0,
                longVolatility: 0.02, shortVolatility: 0.02, correlation: 0.5, yearsToExpiry: 0.1, discountFactor: 0.99)
        ]);
        // Paths = 8 runs AVX2 8-lane path; Paths = 7 runs scalar tail path; BOTH must throw lane 0's numeric_overflow!
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(dualModel, dualKirkPortfolio, basePolicy with { Seed = dualSeed, Paths = 8 }),
            "numeric_overflow", "L2 Dual-fault 8-path AVX2 block must report lane-0 numeric_overflow");
        RequireThrowsCode(() => LowRankFactorMonteCarlo.Run(dualModel, dualKirkPortfolio, basePolicy with { Seed = dualSeed, Paths = 7 }),
            "numeric_overflow", "L2 Dual-fault 7-path scalar tail must report lane-0 numeric_overflow");

        // L3: Scale-safe StdDev when path P&Ls exceed sqrt(Double.MaxValue) (~1.34e154), e.g., ~1e200
        var hugeModel = new LowRankFactorModel(1, 1, [1.0], [0.0], LowRankDriftPolicy.Zero);
        var hugePortfolio = new LowRankMcPortfolio([book0], [new LowRankLinearObligation(0, 0, -1, 1e200)], []);
        var hugeRun1T = LowRankFactorMonteCarlo.Run(hugeModel, hugePortfolio, basePolicy with { Paths = 1024, MaxDegreeOfParallelism = 1, RetainPathPnls = true });
        var hugeRun4T = LowRankFactorMonteCarlo.Run(hugeModel, hugePortfolio, basePolicy with { Paths = 1024, MaxDegreeOfParallelism = 4, RetainPathPnls = true });
        AssertBitIdenticalMcRun(hugeRun4T, hugeRun1T, "L3 Scale-safe StdDev 4T vs 1T");
        Require(double.IsFinite(hugeRun1T.Portfolio.StdDevPnL) && hugeRun1T.Portfolio.StdDevPnL > 0.8e200 && hugeRun1T.Portfolio.StdDevPnL < 1.2e200,
            $"L3 Scale-safe StdDev for 1e200 scale must be finite ~1e200; got {hugeRun1T.Portfolio.StdDevPnL:R}.");
    }

    public static void RunBenchmark()
    {
        Console.WriteLine($"=== P48C Benchmark ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} logical CPUs, .NET {Environment.Version}) ===");

        // 1) Full FTR-scale Low-Rank Factor Monte Carlo: 480,000 curve points (20,000 nodes x 24 months), K = 32, P = 10,000 paths, 50,000 FTR spreads (48,000 obligations + 2,000 options across 4 books)
        const int nodes = 20_000;
        const int months = 24;
        const int F = nodes * months; // 480,000 curve points
        const int K = 32;
        const int P = 10_000;
        const int B = 4;
        const int linearCount = 48_000;
        const int bachelierCount = 1_500;
        const int kirkCount = 500;

        var setupSw = Stopwatch.StartNew();
        var loadings = new double[F * K];
        var idioVols = new double[F];
        // Deterministic fast synthetic Hub -> Zone -> PNode factor loadings across 480,000 curve points
        var rng = new Random(480032);
        var hubLoadings = new double[16 * K];
        for (var i = 0; i < hubLoadings.Length; i++) hubLoadings[i] = (rng.NextDouble() - 0.5) * 1.2;
        for (var n = 0; n < nodes; n++)
        {
            var hub = n & 15;
            var nodeJitter = (unchecked((uint)n * 2654435761u) >> 16) * (1.0 / 65536.0) - 0.5;
            for (var m = 0; m < months; m++)
            {
                var pt = n * months + m;
                var tenorDecay = 1.0 / (1.0 + 0.04 * m);
                // Nodes 0..399 represent pure-factor hub/zone reference points (idioVol = 0);
                // nodes 400..19,999 carry nodal idiosyncratic volatility (0.35 * tenorDecay).
                idioVols[pt] = n < 400 ? 0.0 : 0.35 * tenorDecay;
                var rowBase = pt * K;
                var hubBase = hub * K;
                for (var k = 0; k < K; k++)
                    loadings[rowBase + k] = (hubLoadings[hubBase + k] + 0.15 * nodeJitter * ((k & 3) == 0 ? 1.0 : -0.5)) * tenorDecay;
            }
        }
        var model = new LowRankFactorModel(F, K, loadings, idioVols, LowRankDriftPolicy.Zero);
        var books = ImmutableArray.Create(MakeId(1, 90), MakeId(2, 90), MakeId(3, 90), MakeId(4, 90));

        var obs = ImmutableArray.CreateBuilder<LowRankLinearObligation>(linearCount);
        for (var i = 0; i < linearCount; i++)
        {
            var m = i % months;
            var sinkNode = rng.Next(nodes);
            var srcNode = (sinkNode + 1 + rng.Next(nodes - 1)) % nodes;
            obs.Add(new LowRankLinearObligation(i % B, sinkNode * months + m, srcNode * months + m, (rng.NextDouble() - 0.48) * 50.0));
        }

        // Workload A: 2,000 hub/zone FTR options (ActiveOptionIdioNodes = 0)
        var hubOpts = ImmutableArray.CreateBuilder<LowRankFtrOption>(bachelierCount + kirkCount);
        // Workload B: 1,500 hub/zone options + 500 nodal-idiosyncratic options touching positive-idioVol nodes (ActiveOptionIdioNodes > 0)
        var nodalOpts = ImmutableArray.CreateBuilder<LowRankFtrOption>(bachelierCount + kirkCount);
        for (var j = 0; j < bachelierCount; j++)
        {
            var m = j % months;
            var sinkNode = j % 400;
            var srcNode = (sinkNode + 17) % 400;
            var opt = LowRankFtrOption.Bachelier(j % B, sinkNode * months + m, srcNode * months + m,
                sign: 1.0, quantity: 10.0 + (j % 25),
                right: j % 2 == 0 ? OptionRight.Call : OptionRight.Put,
                baseSinkPrice: 48.0 + (j % 11) - 5.0, baseSourcePrice: 44.0 + (j % 7),
                strike: (j % 9) - 4.0, normalVolatility: 6.5, yearsToExpiry: 0.25 + 0.04 * m, discountFactor: 0.99);
            hubOpts.Add(opt);
            if (j < 375)
            {
                // Place 375 Bachelier options on nodal points with positive idiosyncratic vol (nodes 400..449 across months)
                var nodalSink = 400 + (j % 50);
                var nodalSrc = 400 + ((j + 13) % 50);
                nodalOpts.Add(opt with { SinkPointIndex = nodalSink * months + m, SourcePointIndex = nodalSrc * months + m });
            }
            else
            {
                nodalOpts.Add(opt);
            }
        }
        for (var j = 0; j < kirkCount; j++)
        {
            var m = j % months;
            var sinkNode = (200 + j) % 400;
            var srcNode = (sinkNode + 31) % 400;
            var opt = LowRankFtrOption.Kirk(j % B, sinkNode * months + m, srcNode * months + m,
                quantity: 8.0 + (j % 15),
                baseSinkPrice: 75.0 + (j % 15), baseSourcePrice: 52.0 + (j % 10),
                strike: 6.0, longVolatility: 0.25, shortVolatility: 0.20, correlation: 0.65,
                yearsToExpiry: 0.25 + 0.04 * m, discountFactor: 0.99);
            hubOpts.Add(opt);
            if (j < 125)
            {
                var nodalSink = 450 + (j % 25);
                var nodalSrc = 450 + ((j + 7) % 25);
                nodalOpts.Add(opt with { SinkPointIndex = nodalSink * months + m, SourcePointIndex = nodalSrc * months + m });
            }
            else
            {
                nodalOpts.Add(opt);
            }
        }
        var obsArr = obs.MoveToImmutable();
        var mixedHubPortfolio = new LowRankMcPortfolio(books, obsArr, hubOpts.MoveToImmutable());
        var mixedNodalIdioPortfolio = new LowRankMcPortfolio(books, obsArr, nodalOpts.MoveToImmutable());
        var linearOnlyPortfolio = new LowRankMcPortfolio(books, obsArr, []);
        setupSw.Stop();

        var threads = Math.Max(1, Environment.ProcessorCount);
        var policy1T = new LowRankFactorMcPolicy(LowRankFactorMonteCarlo.PolicyId, 20260480UL, P, 0.95, MaxDegreeOfParallelism: 1, RetainPathPnls: false);
        var policyMT = policy1T with { MaxDegreeOfParallelism = threads };

        // Warm-up (Tier-1 PGO JIT promotion on both MT and 1T paths)
        _ = LowRankFactorMonteCarlo.Run(model, mixedHubPortfolio, policyMT with { Paths = 1024 });
        _ = LowRankFactorMonteCarlo.Run(model, mixedNodalIdioPortfolio, policyMT with { Paths = 1024 });
        _ = LowRankFactorMonteCarlo.Run(model, linearOnlyPortfolio, policyMT with { Paths = 1024 });
        _ = LowRankFactorMonteCarlo.Run(model, mixedHubPortfolio, policy1T with { Paths = 512 });

        const int samples = 3;
        (double MedianMs, double MinMs, double MaxMs, double AllocMiB, LowRankMcRunResult Last) MeasureMc(
            LowRankMcPortfolio target, LowRankFactorMcPolicy runPolicy)
        {
            var times = new double[samples];
            var allocs = new double[samples];
            LowRankMcRunResult last = null!;
            for (var s = 0; s < samples; s++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var allocBefore = GC.GetTotalAllocatedBytes(true);
                var sw = Stopwatch.StartNew();
                last = LowRankFactorMonteCarlo.Run(model, target, runPolicy);
                sw.Stop();
                times[s] = sw.Elapsed.TotalMilliseconds;
                allocs[s] = (GC.GetTotalAllocatedBytes(true) - allocBefore) / (1024.0 * 1024.0);
            }
            Array.Sort(times);
            Array.Sort(allocs);
            return (times[samples / 2], times[0], times[^1], allocs[samples / 2], last);
        }

        // Measure 48,000 linear FTR obligations only (480k pts, K=32, 10k paths)
        var (linMed, linMin, linMax, allocLinMiB, linMT) = MeasureMc(linearOnlyPortfolio, policyMT);

        // Measure 50,000 FTR spreads mixed — hub/zone options (ActiveOptionIdioNodes = 0) — multi-core & 1T
        var (mixMtMed, mixMtMin, mixMtMax, allocMixMiB, mixMT) = MeasureMc(mixedHubPortfolio, policyMT);
        var (mix1tMed, mix1tMin, mix1tMax, _, mix1T) = MeasureMc(mixedHubPortfolio, policy1T);
        AssertBitIdenticalMcRun(mixMT, mix1T, $"Benchmark Hub-Options {threads}T vs 1T");

        // Measure 50,000 FTR spreads mixed — with nodal idiosyncratic options (ActiveOptionIdioNodes > 0) — multi-core & 1T
        var (nodalMtMed, nodalMtMin, nodalMtMax, allocNodalMiB, nodalMT) = MeasureMc(mixedNodalIdioPortfolio, policyMT);
        var nodal1T = LowRankFactorMonteCarlo.Run(model, mixedNodalIdioPortfolio, policy1T);
        AssertBitIdenticalMcRun(nodalMT, nodal1T, $"Benchmark Nodal-Idio-Options {threads}T vs 1T");

        var rssMiB = Environment.WorkingSet / (1024.0 * 1024.0);
        Console.WriteLine($"Setup (480k pts x K=32 model + 50k spreads): {setupSw.Elapsed.TotalMilliseconds:F2} ms");
        Console.WriteLine($"Kernel: {mixMT.Receipt.SimdKernel}, Policy: {mixMT.Receipt.NumericalPolicy}, Generator: {mixMT.Receipt.GeneratorPolicy}");
        Console.WriteLine($"[Linear 48k obligations, 480k pts, K={K}, P={P}, {threads}T, median of {samples}] Median={linMed:F2} ms (min={linMin:F2}, max={linMax:F2}; last pre={linMT.Work.PrecomputeMs:F2}, sim={linMT.Work.SimulationMs:F2}, red={linMT.Work.ReductionMs:F2}), " +
            $"activePts={linMT.Work.ActiveLinearPoints}, activeOptIdioNodes={linMT.Work.ActiveOptionIdioNodes}, alloc={allocLinMiB:F2} MiB, VaR95={linMT.Portfolio.ValueAtRisk:F2}, ES95={linMT.Portfolio.ExpectedShortfall:F2}");
        Console.WriteLine($"[Mixed 50k spreads (hub options) = 48k obl + 1.5k Bach + 500 Kirk, 480k pts, K={K}, P={P}, {threads}T, median of {samples}] Median={mixMtMed:F2} ms (min={mixMtMin:F2}, max={mixMtMax:F2}; last pre={mixMT.Work.PrecomputeMs:F2}, sim={mixMT.Work.SimulationMs:F2}, red={mixMT.Work.ReductionMs:F2}), " +
            $"optPathEvals={mixMT.Work.OptionPathEvaluations:N0}, activeOptIdioNodes={mixMT.Work.ActiveOptionIdioNodes}, alloc={allocMixMiB:F2} MiB, RSS={rssMiB:F1} MiB, VaR95={mixMT.Portfolio.ValueAtRisk:F2}, ES95={mixMT.Portfolio.ExpectedShortfall:F2}");
        Console.WriteLine($"[Mixed 50k spreads (hub options), 1T, median of {samples}] Median={mix1tMed:F2} ms (min={mix1tMin:F2}, max={mix1tMax:F2}; last pre={mix1T.Work.PrecomputeMs:F2}, sim={mix1T.Work.SimulationMs:F2}, red={mix1T.Work.ReductionMs:F2}), " +
            $"speedup={mix1tMed / mixMtMed:F2}x, 1T=={threads}T bit-identical=PASS");
        Console.WriteLine($"[Mixed 50k spreads (nodal-idio options) = 48k obl + 1.5k Bach + 500 Kirk, 480k pts, K={K}, P={P}, {threads}T, median of {samples}] Median={nodalMtMed:F2} ms (min={nodalMtMin:F2}, max={nodalMtMax:F2}; last pre={nodalMT.Work.PrecomputeMs:F2}, sim={nodalMT.Work.SimulationMs:F2}, red={nodalMT.Work.ReductionMs:F2}), " +
            $"optPathEvals={nodalMT.Work.OptionPathEvaluations:N0}, activeOptIdioNodes={nodalMT.Work.ActiveOptionIdioNodes}, alloc={allocNodalMiB:F2} MiB, RSS={rssMiB:F1} MiB, VaR95={nodalMT.Portfolio.ValueAtRisk:F2}, ES95={nodalMT.Portfolio.ExpectedShortfall:F2}, 1T=={threads}T bit-identical=PASS");

        // 2) Side-level CSR + Intra-hub Cancellation Skipping benchmark: 100 nodes x 6 months, 600 intra-hub FTR spreads, 6 per-month hub bumps (13 scenarios)
        RunSideCsrCancellationBenchmark();
    }

    private static void RunSideCsrCancellationBenchmark()
    {
        var rev = new DefinitionRevision(MakeId(1, 91), MakeId(2, 91));
        var refRev = new ReferenceRevision(MakeId(3, 91), MakeId(4, 91));
        ReferenceKey R(string c) => new(refRev, c);
        CurveKey C(string c) => new(rev, c);
        var one = ExactDecimal.Parse("1");
        var negOne = ExactDecimal.Parse("-1");
        var at = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var usd = R("USD");
        var qty = new QuantitySpecification(R("MWh"), R("power"), R("energy"), R("MWh"), R("energy"));
        var outQ = new QuoteSpecification(R("outright"), QuoteKind.Outright, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));
        var basQ = new QuoteSpecification(R("basis"), QuoteKind.Basis, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.01"), ExactDecimal.Parse("-10000"), ExactDecimal.Parse("10000"));

        const int nodeCount = 100;
        const int months = 6;
        const int spreadCount = 600;
        var contracts = new List<MarketContract>();
        var series = new List<MarketSeries>();
        var curves = new List<Curve>();
        var selections = new List<SelectedObservation>();
        var nextId = 1000;

        var hubCks = new ContractKey[months];
        for (var m = 0; m < months; m++)
        {
            var from = new DateOnly(2026, 3, 1).AddMonths(m);
            var to = from.AddMonths(1);
            var exp = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            hubCks[m] = new ContractKey(rev, MakeId(nextId++, 91));
            contracts.Add(new MarketContract(hubCks[m], ContractKind.Forward, from, to, exp, null));
            var sk = new SeriesKey(rev, MakeId(nextId++, 91));
            series.Add(new MarketSeries(sk, hubCks[m], outQ.Key, null));
            selections.Add(new SelectedObservation(new InputKey(sk, InputUse.Variable),
                new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 91)), sk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse((45 + m).ToString(CultureInfo.InvariantCulture)))));
        }
        var hubCurve = new Curve(C("hub"), outQ.Key, R("hub"), R("peak"), new(SettlementKind.Index, R("idx_hub"), null), CurveRule.Direct, [.. hubCks], [], ObservationRole.TraderMark, R("src"), null);
        curves.Add(hubCurve);

        var nodeCurves = new CurveKey[nodeCount];
        var nodeOutCks = new ContractKey[nodeCount][];
        var nodeOutMcs = new MarketContract[nodeCount][];
        var nodeFixSeries = new SeriesKey[nodeCount][];
        for (var i = 0; i < nodeCount; i++)
        {
            var bCks = new ContractKey[months];
            var oCks = new ContractKey[months];
            var oMcs = new MarketContract[months];
            var fSks = new SeriesKey[months];
            var hMaps = new ConstituentMapping[months];
            var bMaps = new ConstituentMapping[months];
            for (var m = 0; m < months; m++)
            {
                var from = new DateOnly(2026, 3, 1).AddMonths(m);
                var to = from.AddMonths(1);
                var exp = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                bCks[m] = new ContractKey(rev, MakeId(nextId++, 91));
                oCks[m] = new ContractKey(rev, MakeId(nextId++, 91));
                oMcs[m] = new MarketContract(oCks[m], ContractKind.Forward, from, to, exp, null);
                contracts.Add(new MarketContract(bCks[m], ContractKind.Forward, from, to, exp, null));
                contracts.Add(oMcs[m]);
                var bsk = new SeriesKey(rev, MakeId(nextId++, 91));
                var osk = new SeriesKey(rev, MakeId(nextId++, 91));
                fSks[m] = osk;
                series.Add(new MarketSeries(bsk, bCks[m], basQ.Key, null));
                series.Add(new MarketSeries(osk, oCks[m], outQ.Key, null));
                selections.Add(new SelectedObservation(new InputKey(bsk, InputUse.Variable),
                    new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++, 91)), bsk, R("src"), ObservationRole.TraderMark, PublicationState.Final, at, ExactDecimal.Parse(((i % 11) - 5 + 0.1 * m).ToString("F2", CultureInfo.InvariantCulture)))));
                hMaps[m] = new ConstituentMapping(oCks[m], hubCks[m]);
                bMaps[m] = new ConstituentMapping(oCks[m], bCks[m]);
            }
            var bk = C($"b_{i}");
            var nk = C($"n_{i}");
            nodeCurves[i] = nk; nodeOutCks[i] = oCks; nodeOutMcs[i] = oMcs; nodeFixSeries[i] = fSks;
            curves.Add(new Curve(bk, basQ.Key, R($"l_{i}"), R("peak"), new(SettlementKind.Index, R($"ib_{i}"), null), CurveRule.Direct, [.. bCks], [], ObservationRole.TraderMark, R("src"), null));
            curves.Add(new Curve(nk, outQ.Key, R($"l_{i}"), R("peak"), new(SettlementKind.Index, R($"in_{i}"), null), CurveRule.Add, [.. oCks],
                [new(InputSlot.Base, hubCurve.Key, SourceExpiryRule.RequireLive, [.. hMaps]), new(InputSlot.Spread, bk, SourceExpiryRule.RequireLive, [.. bMaps])], null, null, null));
        }

        var model = new CurveModel(rev, refRev, [qty], [outQ, basQ], contracts, curves, [], [], series);
        var snapshot = new MarketSnapshot(MakeId(99, 91), rev, at, at, InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [.. selections]);
        var cal = new CalendarDefinition(R("cal"), new(2026, 1, 1), new(2028, 1, 1), 0, [], CalendarDefinition.Implementation);
        var calPolicy = SideCalendarPolicy.UseOne(cal, true, true, true);

        // Shared nodal FloatingSides (100 nodes x 6 months = 600 shared Sides reused across 600 intra-hub spreads!)
        var sharedSides = new FloatingSide[nodeCount, months];
        var reqSet = new HashSet<CurveRequest>();
        for (var i = 0; i < nodeCount; i++)
        {
            for (var m = 0; m < months; m++)
            {
                var mc = nodeOutMcs[i][m];
                var fix = new IndexFixing(R($"in_{i}"), outQ.Key, mc.DeliveryFrom, mc.DeliveryTo, mc.Expiry, nodeFixSeries[i][m], R("src"), IndexFixing.SupportedImplementation);
                var req = new CurveRequest(nodeCurves[i], nodeOutCks[i][m]);
                reqSet.Add(req);
                sharedSides[i, m] = new FloatingSide(MakeId(nextId++, 91), PriceSettlementSelection.CurveTarget(R($"in_{i}")), outQ, new Quantity(one, qty.Key),
                    mc.DeliveryFrom, mc.DeliveryTo, [fix], mc.Expiry.AddDays(15), FloatingAveraging.MonthlyIndexPrice, [new SwapProjection(req, mc)], FloatingSide.IndexedImplementation, calPolicy);
            }
        }

        var instruments = new List<Instrument>(spreadCount);
        var positions = new List<RiskPosition>(spreadCount);
        for (var s = 0; s < spreadCount; s++)
        {
            var m = s % months;
            var sink = (s * 7) % nodeCount;
            var src = (sink + 1 + (s % (nodeCount - 1))) % nodeCount;
            var swap = new FinancialSwapInstrument(MakeId(nextId++, 91),
                [new SideMembership(sharedSides[sink, m], one), new SideMembership(sharedSides[src, m], negOne)],
                FinancialSwapInstrument.Implementation, discounting: false);
            instruments.Add(swap);
            positions.Add(new RiskPosition(MakeId(nextId++, 91), MakeId(nextId++, 91), MakeId(500 + (s % 4), 91), swap.Id,
                new Quantity(ExactDecimal.Parse("25"), qty.Key), new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)));
        }

        var reqs = reqSet.ToImmutableArray();
        var ctx = new ResolvedCalculationContext(MakeId(200, 91), "side-csr-bench", at, at, at, at);
        var exported = model.Compile(snapshot, reqs, false, ctx);
        var plan = ConnectedCurves.Compile(exported.Definitions, reqs.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray(), ctx,
            new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
        var prepared = RiskEngine.PrepareConnected(ConnectedValuation.Prepare(ConnectedScenario.Base(plan), snapshot),
            reqs.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]),
            [new ValuationPortfolio([.. instruments], [.. positions], new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, new ExplicitDiscounting(one, DiscountFactorSource.Undiscounted)))],
            model.Build(snapshot, []));
        var hubBumps = Enumerable.Range(0, months)
            .Select(m => new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(hubCurve.Key, hubCks[m]), PriceUnit.FromQuote(outQ), one, ConnectedRiskBump.Convention))
            .ToImmutableArray();

        // Warm-up
        _ = RiskEngine.CalculateExactCore(prepared, hubBumps, [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, 1, enableCancellationSkipping: true);

        var swOff = Stopwatch.StartNew();
        var runOff = RiskEngine.CalculateExactCore(prepared, hubBumps, [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, 1, enableCancellationSkipping: false);
        swOff.Stop();

        var swOn = Stopwatch.StartNew();
        var runOn = RiskEngine.CalculateExactCore(prepared, hubBumps, [], RiskEngine.ExactNumericalPolicy, default, RiskDetail.Books, 1, enableCancellationSkipping: true);
        swOn.Stop();

        AssertExactRunParity(runOn, runOff, "Side-CSR bench enabled vs disabled");
        Console.WriteLine($"[Side-CSR + Cancellation Skipping: 100 nodes x 6m, 600 intra-hub FTR spreads, 6 hub bumps (13 scenarios)] " +
            $"Off={swOff.Elapsed.TotalMilliseconds:F2} ms (unitCalls={runOff.Work.UnitPricerCalls}, sideHits={runOff.Work.IndexedSideHits}) -> " +
            $"On={swOn.Elapsed.TotalMilliseconds:F2} ms (unitCalls={runOn.Work.UnitPricerCalls}, skipped={runOn.Work.SkippedCancellations}, sideHits={runOn.Work.IndexedSideHits}), " +
            $"speedup={swOff.Elapsed.TotalMilliseconds / swOn.Elapsed.TotalMilliseconds:F2}x, exactRationalParity=PASS");
    }
}
