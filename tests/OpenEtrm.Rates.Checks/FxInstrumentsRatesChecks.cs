using System.Collections.Immutable;
using System.Globalization;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Calculation;
using OpenEtrm.MarketData.Fx;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Rates;
using OpenEtrm.Shared.Numerics;

internal static class FxInstrumentsRatesChecks
{
    internal static int Run()
    {
        var passed = 0;
        void Check(string label, Action test) { test(); Console.WriteLine("PASS " + label); passed++; }
        void Reject(string code, Action test)
        {
            try { test(); }
            catch (MarketDataException e) when (e.Code == code) { return; }
            throw new Exception("Expected MarketDataException code '" + code + "'");
        }

        var catalogId = Guid.NewGuid();
        var refRev = new ReferenceRevision(catalogId, Guid.NewGuid());
        var defRev = new DefinitionRevision(catalogId, Guid.NewGuid());
        ReferenceKey R(string code) => new(refRev, code);
        var eur = R("eur");
        var usd = R("usd");
        var cad = R("cad");
        var source = R("desk_rates");

        var at = DateTimeOffset.Parse("2031-01-01T00:00:00Z", CultureInfo.InvariantCulture);
        var known = at.AddHours(1);
        var spotDate = new DateOnly(2031, 1, 1);
        var nearDate = new DateOnly(2031, 7, 1);
        var farDate = new DateOnly(2032, 1, 1);

        // Two distinct yield curves: EUR OIS (2% simple) and USD OIS (5% simple), both with exact 1Y pillar at 2032-01-01.
        // Under actual_365_fixed, simple:
        //   DF_EUR(2032-01-01) = 1 / 1.02
        //   DF_USD(2032-01-01) = 1 / 1.05
        var eurSeries1 = new SeriesKey(defRev, Guid.NewGuid());
        var eurSeries2 = new SeriesKey(defRev, Guid.NewGuid());
        var usdSeries1 = new SeriesKey(defRev, Guid.NewGuid());
        var usdSeries2 = new SeriesKey(defRev, Guid.NewGuid());
        var conv = RateConventionSet.Parse("actual_365_fixed", "simple", "log_linear_discount", "none", "decimal_per_year");
        var eurCurveDef = new RateCurveDefinition(new(defRev, "eur_ois"), eur, source, conv,
            [new("6M", eurSeries1, nearDate), new("1Y", eurSeries2, farDate)], Guid.NewGuid(), 1);
        var usdCurveDef = new RateCurveDefinition(new(defRev, "usd_ois"), usd, source, conv,
            [new("6M", usdSeries1, nearDate), new("1Y", usdSeries2, farDate)], Guid.NewGuid(), 1);

        var eurObs1 = new MarketObservation(new(catalogId, Guid.NewGuid()), eurSeries1, source, ObservationRole.Parameter, PublicationState.Final, at, ExactDecimal.Parse("0.02"));
        var eurObs2 = new MarketObservation(new(catalogId, Guid.NewGuid()), eurSeries2, source, ObservationRole.Parameter, PublicationState.Final, at, ExactDecimal.Parse("0.02"));
        var usdObs1 = new MarketObservation(new(catalogId, Guid.NewGuid()), usdSeries1, source, ObservationRole.Parameter, PublicationState.Final, at, ExactDecimal.Parse("0.05"));
        var usdObs2 = new MarketObservation(new(catalogId, Guid.NewGuid()), usdSeries2, source, ObservationRole.Parameter, PublicationState.Final, at, ExactDecimal.Parse("0.05"));

        var snapshot = new MarketSnapshot(Guid.NewGuid(), defRev, at, at,
            InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering,
            [
                new(new(eurSeries1, InputUse.Variable), eurObs1),
                new(new(eurSeries2, InputUse.Variable), eurObs2),
                new(new(usdSeries1, InputUse.Variable), usdObs1),
                new(new(usdSeries2, InputUse.Variable), usdObs2),
            ]).WithKnowledge(Guid.NewGuid(), known);

        var eurMapping = new CurrencyDiscountCurve(Guid.NewGuid(), eur, eurCurveDef);
        var usdMapping = new CurrencyDiscountCurve(Guid.NewGuid(), usd, usdCurveDef);
        var defaults = new Dictionary<ReferenceKey, CurrencyDiscountCurve?>
        {
            [eur] = eurMapping,
            [usd] = usdMapping,
        };

        var fxTable = new FxObservedTable(
            catalogId, Guid.NewGuid(), 1, "desk_fx", "Desk FX Table",
            refRev, spotDate, FxObservedTable.LinearDaysInterpolation, FxObservedTable.NoExtrapolation,
            at, known,
            [
                new(eur, usd, spotDate, ExactDecimal.Parse("1.10"), true),
                new(eur, usd, nearDate, ExactDecimal.Parse("1.12"), false),
                new(eur, usd, farDate, ExactDecimal.Parse("1.15"), false),
                new(usd, cad, spotDate, ExactDecimal.Parse("1.25"), true),
                new(usd, cad, farDate, ExactDecimal.Parse("1.28"), false),
            ]);

        var fxBinding = new FxValuationBinding(fxTable, ImmutableDictionary.CreateRange([
            KeyValuePair.Create((eur, usd), ImmutableArray.Create(new FxTableLeg(eur, usd, false))),
            KeyValuePair.Create((usd, eur), ImmutableArray.Create(new FxTableLeg(eur, usd, true))),
            KeyValuePair.Create((eur, cad), ImmutableArray.Create(new FxTableLeg(eur, usd, false), new FxTableLeg(usd, cad, false))),
        ]));

        var resolvedContext = new ResolvedCalculationContext(snapshot.Knowledge!.ContextId, "fx_inst_check_manifest_v1", at, known, at, at);
        var emptyPlan = ConnectedCurves.Compile([], [], resolvedContext, new EmptyCurveBindingResolver());
        var baseValuation = ConnectedValuation.Prepare(ConnectedScenario.Base(emptyPlan), snapshot).WithFxTables([fxTable]);

        static decimal ToDecimal(ExactMoney money) =>
            decimal.Parse(money.Format(new AmountFormat(18, CashTieRule.ToEven, false, false)), CultureInfo.InvariantCulture);

        Check("FX Forward TwoCurveSpotPv matches exact algebraic two-curve oracle in both Quote (USD) and Base (EUR) valuation currencies", () =>
        {
            // Buy 1,000,000 EUR / Sell 1,120,000 USD on 2032-01-01 (K = 1.12)
            // Independent algebraic oracle:
            //   DF_EUR(1Y) = 1 / 1.02 = 0.980392156862745098 (18dp HalfEven)
            //   DF_USD(1Y) = 1 / 1.05 = 0.952380952380952381 (18dp HalfEven)
            //   Unit PV_USD = 1.10 * DF_EUR - 1.12 * DF_USD
            //   Position PV_USD = 1_000_000 * Unit PV_USD
            //   Unit PV_EUR = DF_EUR - (1.12 / 1.10) * DF_USD = Unit PV_USD / 1.10 (exact numeraire invariance!)
            var k = ExactDecimal.Parse("1.12");
            var fwdUsd = new FxForwardInstrument(
                FxForwardInstrument.CanonicalId(catalogId, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, true),
                eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, true);
            var fwdEur = new FxForwardInstrument(
                FxForwardInstrument.CanonicalId(catalogId, eur, usd, eur, FxValuationPolicy.TwoCurveSpotPv, farDate, k, true),
                eur, usd, eur, FxValuationPolicy.TwoCurveSpotPv, farDate, k, true);

            var disc = new MultiCurrencyDefaultDiscounting(
                [fwdUsd.BaseSide.Payment, fwdUsd.QuoteSide.Payment], snapshot, true, defaults);

            var valUsd = baseValuation.PV(fwdUsd, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, disc, fxBinding);
            var valEur = baseValuation.PV(fwdEur, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, disc, fxBinding);

            var dfEur = ExactDecimal.Parse("0.980392156862745098");
            var dfUsd = ExactDecimal.Parse("0.952380952380952381");
            var expectedUsd = ExactMoney.FromMoney(new Money(ExactDecimal.Parse("1.10"), usd)).Scale(dfEur)
                .Subtract(ExactMoney.FromMoney(new Money(k, usd)).Scale(dfUsd));
            if (valUsd.PresentValue != expectedUsd)
                throw new Exception($"FX Forward USD PV mismatch: expected {expectedUsd.ToExactString()}, got {valUsd.PresentValue.ToExactString()}");

            // Numeraire invariance: PV_EUR * 1.10 == PV_USD exactly!
            var eurTimesSpotText = valEur.PresentValue.Scale(ExactDecimal.Parse("1.10")).ToExactString();
            if (eurTimesSpotText != valUsd.PresentValue.ToExactString())
                throw new Exception($"Numeraire invariance failed: PV_EUR*S0={eurTimesSpotText}, PV_USD={valUsd.PresentValue.ToExactString()}");

            // Side contributions retain native currency and translated ValuationContribution
            if (valUsd.Sides[0].Contribution.Currency != eur || valUsd.Sides[0].ValuationContribution.Currency != usd ||
                valUsd.Sides[0].FxFactor != new SignedRatio(11, 10) ||
                valUsd.Sides[1].Contribution.Currency != usd || valUsd.Sides[1].FxFactor is not null)
                throw new Exception("FX Forward SideContribution native/translated currency metadata mismatch.");
        });

        Check("FX Forward ObservedForwardPv matches exact (F(T) - K) * DF_val(T) without requiring foreign discount curve", () =>
        {
            var k = ExactDecimal.Parse("1.12");
            var fwdObs = new FxForwardInstrument(
                FxForwardInstrument.CanonicalId(catalogId, eur, usd, usd, FxValuationPolicy.ObservedForwardPv, farDate, k, true),
                eur, usd, usd, FxValuationPolicy.ObservedForwardPv, farDate, k, true);

            // Supply ONLY USD discount curve (no EUR curve!) — ObservedForwardPv must succeed cleanly!
            var usdOnlyDefaults = new Dictionary<ReferenceKey, CurrencyDiscountCurve?> { [usd] = usdMapping };
            var disc = new MultiCurrencyDefaultDiscounting([fwdObs.QuoteSide.Payment], snapshot, true, usdOnlyDefaults);

            var val = baseValuation.PV(fwdObs, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, disc, fxBinding);
            // F(2032-01-01) = 1.15, K = 1.12, DF_USD = 0.952380952380952381 -> (1.15 - 1.12) * DF_USD
            var dfUsd = ExactDecimal.Parse("0.952380952380952381");
            var expected = ExactMoney.Parse("0.03", usd).Scale(dfUsd);
            if (val.PresentValue != expected)
                throw new Exception($"ObservedForwardPv mismatch: expected {expected.ToExactString()}, got {val.PresentValue.ToExactString()}");
        });

        Check("FX Swap (4 CurrencyCashSides, uneven ratio) matches exact algebraic oracle under both TwoCurveSpotPv and ObservedForwardPv", () =>
        {
            // Near: Buy 1 EUR / Sell 1.11 USD on 2031-07-01
            // Far:  Sell 1.5 EUR / Buy (1.5 * 1.14) USD on 2032-01-01  (FarBaseRatio = 3/2)
            var nearRate = ExactDecimal.Parse("1.11");
            var farRate = ExactDecimal.Parse("1.14");
            var farRatio = new ExactRatio(3, 2);

            var swapTwoCurve = new FxSwapInstrument(
                FxSwapInstrument.CanonicalId(catalogId, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, nearDate, nearRate, farDate, farRate, farRatio, true),
                eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, nearDate, nearRate, farDate, farRate, farRatio, true);
            if (swapTwoCurve.Sides.Length != 4) throw new Exception("FX Swap must compose exactly 4 CurrencyCashSides.");

            var disc = new MultiCurrencyDefaultDiscounting(
                [swapTwoCurve.NearBaseSide.Payment, swapTwoCurve.NearQuoteSide.Payment, swapTwoCurve.FarBaseSide.Payment, swapTwoCurve.FarQuoteSide.Payment],
                snapshot, true, defaults);
            var val = baseValuation.PV(swapTwoCurve, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, disc, fxBinding);

            var dfEurNear = PaymentDiscount.Resolve(true, eur, nearDate, snapshot, eurMapping).Factor;
            var dfUsdNear = PaymentDiscount.Resolve(true, usd, nearDate, snapshot, usdMapping).Factor;
            var dfEurFar = PaymentDiscount.Resolve(true, eur, farDate, snapshot, eurMapping).Factor;
            var dfUsdFar = PaymentDiscount.Resolve(true, usd, farDate, snapshot, usdMapping).Factor;

            // Oracle: S_0 * (DF_EUR(T1) - 1.5 * DF_EUR(T2)) + (1.5 * K_far * DF_USD(T2) - K_near * DF_USD(T1))
            var baseLeg = ExactMoney.Parse("1.10", usd).Scale(dfEurNear)
                .Subtract(ExactMoney.Parse("1.10", usd).Scale(farRatio).Scale(dfEurFar));
            var quoteLeg = ExactMoney.FromMoney(new Money(farRate, usd)).Scale(farRatio).Scale(dfUsdFar)
                .Subtract(ExactMoney.FromMoney(new Money(nearRate, usd)).Scale(dfUsdNear));
            var expected = baseLeg.Add(quoteLeg);
            if (val.PresentValue != expected)
                throw new Exception($"FX Swap TwoCurveSpotPv mismatch: expected {expected.ToExactString()}, got {val.PresentValue.ToExactString()}");

            // ObservedForwardPv swap oracle:
            //   (F(T1) - K_near) * DF_USD(T1) + 1.5 * (K_far - F(T2)) * DF_USD(T2)
            //   F(T1) = 1.12, F(T2) = 1.15 -> (0.01) * DF_USD(T1) + 1.5 * (-0.01) * DF_USD(T2)
            var swapObs = new FxSwapInstrument(
                FxSwapInstrument.CanonicalId(catalogId, eur, usd, usd, FxValuationPolicy.ObservedForwardPv, nearDate, nearRate, farDate, farRate, farRatio, true),
                eur, usd, usd, FxValuationPolicy.ObservedForwardPv, nearDate, nearRate, farDate, farRate, farRatio, true);
            var discObs = new MultiCurrencyDefaultDiscounting(
                [swapObs.NearQuoteSide.Payment, swapObs.FarQuoteSide.Payment], snapshot, true, defaults);
            var valObs = baseValuation.PV(swapObs, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, discObs, fxBinding);
            var expectedObs = ExactMoney.Parse("0.01", usd).Scale(dfUsdNear)
                .Subtract(ExactMoney.Parse("0.01", usd).Scale(farRatio).Scale(dfUsdFar));
            if (valObs.PresentValue != expectedObs)
                throw new Exception($"FX Swap ObservedForwardPv mismatch: expected {expectedObs.ToExactString()}, got {valObs.PresentValue.ToExactString()}");
        });

        Check("D516 5-gate cross-book unit reuse + FX Delta/Gamma (RiskEngine.WithFxShifts) + independent Base & Quote Rate Rho", () =>
        {
            var k = ExactDecimal.Parse("1.12");
            var id = FxForwardInstrument.CanonicalId(catalogId, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, true);
            var instA = new FxForwardInstrument(id, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, true);
            var instB = new FxForwardInstrument(id, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, true);

            // Gate 1 & 2: InstrumentIdentityMap.Retain collapses identical economics across two books with separate bindingIds
            var identityMap = new InstrumentIdentityMap(catalogId);
            var retainedA = identityMap.Retain(instA);
            var retainedB = identityMap.Retain(instB);
            if (!ReferenceEquals(retainedA, retainedB))
                throw new Exception("InstrumentIdentityMap.Retain failed to share canonical FxForwardInstrument.");

            // Different economic terms under same ID must fail
            Reject("instrument_identity", () => identityMap.Retain(
                new FxForwardInstrument(id, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, ExactDecimal.Parse("1.13"), true)));

            var bookA = Guid.NewGuid();
            var bookB = Guid.NewGuid();
            var tradeA = new Trade(Guid.NewGuid(), bookA, [new(Guid.NewGuid(), retainedA, new(ExactDecimal.Parse("1000000"), eur))]);
            var tradeB = new Trade(Guid.NewGuid(), bookB, [new(Guid.NewGuid(), retainedB, new(ExactDecimal.Parse("-400000"), eur))]);

            var disc = new MultiCurrencyDefaultDiscounting(
                [retainedA.BaseSide.Payment, retainedA.QuoteSide.Payment], snapshot, true, defaults);
            var setup = new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, disc)
            {
                FxBinding = fxBinding
            };
            var portfolio = ValuationPortfolio.FromTrades([tradeA, tradeB], setup);
            var prepared = RiskEngine.PrepareConnected(baseValuation, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, [portfolio]);

            // Base valuation evaluates the shared unit ONCE across both books (D516 Gate 3)!
            var baseRun = RiskEngine.CalculateExact(prepared, [], RiskEngine.ExactNumericalPolicy);
            if (baseRun.Work.UnitPricerCalls != 1 || baseRun.Work.UniqueInstruments != 1 || baseRun.Work.PositionCount != 2)
                throw new Exception($"Expected 1 unit pricer call across 2 books, got calls={baseRun.Work.UnitPricerCalls}, unique={baseRun.Work.UniqueInstruments}");

            var baseBookA = baseRun.Groups[0].BaseValues.Single(v => v.BookId == bookA).Value;
            var baseBookB = baseRun.Groups[0].BaseValues.Single(v => v.BookId == bookB).Value;
            // Book B holds -0.4x Book A -> exact linear scaling
            if (baseBookB != baseBookA.Scale(ExactDecimal.Parse("-0.4")))
                throw new Exception("Signed notional scaling across books failed.");

            // FX shift (+0.01 / -0.01 on EUR/USD) via RiskEngine.WithFxShifts:
            // Must invalidate cache and reprice with exact Delta = +1,000,000 * DF_EUR(1Y) for Book A!
            var upPrepared = RiskEngine.WithFxShifts(prepared, [new FxShift(eur, usd, ExactDecimal.Parse("0.01"), FxShift.ParentAdditive)]);
            var downPrepared = RiskEngine.WithFxShifts(prepared, [new FxShift(eur, usd, ExactDecimal.Parse("-0.01"), FxShift.ParentAdditive)]);
            var upBookA = RiskEngine.CalculateExact(upPrepared, [], RiskEngine.ExactNumericalPolicy).Groups[0].BaseValues.Single(v => v.BookId == bookA).Value;
            var downBookA = RiskEngine.CalculateExact(downPrepared, [], RiskEngine.ExactNumericalPolicy).Groups[0].BaseValues.Single(v => v.BookId == bookA).Value;

            var upDiff = upBookA.Subtract(baseBookA);
            var downDiff = baseBookA.Subtract(downBookA);
            var dfEur = ExactDecimal.Parse("0.980392156862745098");
            var expectedStep = ExactMoney.Parse("10000", usd).Scale(dfEur); // 1,000,000 * 0.01 * DF_EUR
            if (upDiff != expectedStep || downDiff != expectedStep)
                throw new Exception($"FX Delta step mismatch: expected {expectedStep.ToExactString()}, got up={upDiff.ToExactString()}, down={downDiff.ToExactString()}");

            // Independent Base (EUR OIS) and Quote (USD OIS) ParallelRateShift Rate Rho!
            var eurRateUp = baseValuation.WithScenario(baseValuation.Scenario.WithLayer([], null, [],
                [new ParallelRateShift(eurCurveDef.Key, ExactDecimal.Parse("0.0001"), ParallelRateShift.Convention)]));
            var usdRateUp = baseValuation.WithScenario(baseValuation.Scenario.WithLayer([], null, [],
                [new ParallelRateShift(usdCurveDef.Key, ExactDecimal.Parse("0.0001"), ParallelRateShift.Convention)]));

            var eurUpPv = eurRateUp.PV(retainedA, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, disc, fxBinding).PresentValue;
            var usdUpPv = usdRateUp.PV(retainedA, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, disc, fxBinding).PresentValue;
            var baseUnitPv = baseValuation.PV(retainedA, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, disc, fxBinding).PresentValue;

            // Higher EUR rate lowers DF_EUR -> lowers Long EUR forward PV (negative EUR Rho)
            // Higher USD rate lowers DF_USD -> lowers short USD leg liability -> raises PV (positive USD Rho)
            if (ToDecimal(eurUpPv) >= ToDecimal(baseUnitPv))
                throw new Exception("Expected negative Base (EUR) Rate Rho on long EUR/USD forward.");
            if (ToDecimal(usdUpPv) <= ToDecimal(baseUnitPv))
                throw new Exception("Expected positive Quote (USD) Rate Rho on long EUR/USD forward.");

            // Check exact independent rate shift formula:
            //   DF_EUR(+1bp) = 1 / 1.0201; DF_USD(+1bp) = 1 / 1.0501
            var dfEurShift = new ZeroRateCurve(eurCurveDef).Build(snapshot with
            {
                Selections = snapshot.Selections.Select(s => s.Input.Series == eurSeries2
                    ? s with { Observation = s.Observation with { Value = ExactDecimal.Parse("0.0201") } } : s).ToImmutableArray()
            }).Values[1].DiscountFactor;
            var expectedEurShiftPv = ExactMoney.Parse("1.10", usd).Scale(ExactDecimal.Parse(dfEurShift))
                .Subtract(ExactMoney.FromMoney(new Money(k, usd)).Scale(ExactDecimal.Parse("0.952380952380952381")));
            if (eurUpPv != expectedEurShiftPv)
                throw new Exception($"EUR Rate Rho exact mismatch: expected {expectedEurShiftPv.ToExactString()}, got {eurUpPv.ToExactString()}");
        });

        Check("FX instruments enforce fail-closed refusals: overdue delivery, missing FX table, missing path, future FX table knowledge, invalid swap dates", () =>
        {
            var k = ExactDecimal.Parse("1.12");
            var overdueDate = new DateOnly(2030, 12, 31);
            var overdueFwd = new FxForwardInstrument(
                FxForwardInstrument.CanonicalId(catalogId, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, overdueDate, k, false),
                eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, overdueDate, k, false);
            var undisc = new ExplicitDiscounting(ExactDecimal.Parse("1"), DiscountFactorSource.Undiscounted);
            Reject("fx_delivery_due", () => baseValuation.PV(overdueFwd, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, undisc, fxBinding));

            var futureFwd = new FxForwardInstrument(
                FxForwardInstrument.CanonicalId(catalogId, eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, false),
                eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, false);
            // Missing FX binding -> fx_table_not_selected
            Reject("fx_table_not_selected", () => baseValuation.PV(futureFwd, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, undisc, null));
            // Missing table bound on ConnectedValuation -> fx_bundle_missing
            var unboundVal = ConnectedValuation.Prepare(ConnectedScenario.Base(emptyPlan), snapshot);
            Reject("fx_bundle_missing", () => unboundVal.PV(futureFwd, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, undisc, fxBinding));
            // FX table known AFTER knowledge cutoff -> fx_bundle_knowledge
            var futureTable = new FxObservedTable(
                catalogId, Guid.NewGuid(), 1, "future_fx", "Future FX", refRev, spotDate,
                FxObservedTable.LinearDaysInterpolation, FxObservedTable.NoExtrapolation,
                at, known.AddSeconds(1),
                [new(eur, usd, spotDate, ExactDecimal.Parse("1.10"), true)]);
            Reject("fx_bundle_knowledge", () => unboundVal.WithFxTables([futureTable]));
            // Missing explicit path -> fx_path
            var emptyPaths = new FxValuationBinding(fxTable, ImmutableDictionary<(ReferenceKey, ReferenceKey), ImmutableArray<FxTableLeg>>.Empty);
            Reject("fx_path", () => baseValuation.PV(futureFwd, ImmutableDictionary<CurveRequest, CurvePointKey>.Empty, null, undisc, emptyPaths));
            // Invalid swap dates (near >= far) -> fx_instrument_definition
            Reject("fx_instrument_definition", () => new FxSwapInstrument(
                Guid.NewGuid(), eur, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, farDate, k, ExactRatio.One, false));
            // Same currency pair -> fx_instrument_definition
            Reject("fx_instrument_definition", () => new FxForwardInstrument(
                Guid.NewGuid(), usd, usd, usd, FxValuationPolicy.TwoCurveSpotPv, farDate, k, false));
            // Valuation currency outside pair -> fx_instrument_definition
            Reject("fx_instrument_definition", () => new FxForwardInstrument(
                Guid.NewGuid(), eur, usd, cad, FxValuationPolicy.TwoCurveSpotPv, farDate, k, false));
        });

        return passed;
    }

    private sealed class EmptyCurveBindingResolver : ICurveBindingResolver
    {
        public CurveKey Resolve(LogicalCurveKey logical, ResolvedCalculationContext context) =>
            throw new MarketDataException("fx_test", "Unexpected curve lookup.");
        public void RequireVisible(CurveKey exact, ResolvedCalculationContext context) { }
    }
}
