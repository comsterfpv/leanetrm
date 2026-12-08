using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Calculation;
using OpenEtrm.MarketData.Options;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Risk.Soa;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;
using OpenEtrm.Shared.Temporal;

internal static class FtrSoaKernelChecks
{
    public static int Run()
    {
        CheckCurveTopologyCodecAndDagValidation();
        CheckMarketSlabViewAndPolicyRefusals();
        CheckIndependentEndToEndOracleAgainstRiskEngine();
        CheckCancellationSkippingBitIdentityProof();
        CheckLinearAcceleratorEquivalenceAndCancellationDiagnostics();
        CheckStrictDeterminismAcrossThreadsAndPermutations();
        CheckAdversarialEdgeCasesAndFastPathParity();
        CheckAdversarialReviewHardeningRegressions();
        Console.WriteLine("PASS p48d SoA curve DAG & FTR compute kernel: topology codec, DAG/slab validation, RiskEngine/LatticeDecimal oracles, cancellation-skipping bit-identity, linear incidence accelerator parity, 1T/2T/4T/8T + permutation determinism, adversarial edge-case parity, and review hardening regressions");
        return 8;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void ExpectMarketError(Action action, string expectedCode, string label)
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
            throw new Exception($"{label}: expected MarketDataException('{expectedCode}'), got '{ex.Code}' ({ex.Message})");
        }
        throw new Exception($"{label}: expected MarketDataException('{expectedCode}'), but succeeded.");
    }

    private static void RequireClose(double actual, double expected, double absTol, double relTol, string label)
    {
        var diff = Math.Abs(actual - expected);
        var scale = Math.Max(Math.Abs(expected), 1.0);
        if (diff > absTol && diff > relTol * scale)
            throw new Exception($"{label}: got {actual:R}, expected {expected:R}, diff={diff:E3} (rel={diff / scale:E3}).");
    }

    private static Guid MakeId(int n) => Guid.Parse($"48d00000-0000-0000-0000-{n:000000000000}");

    private sealed class SimpleBindingResolver(HashSet<CurveKey> visible) : ICurveBindingResolver
    {
        public CurveKey Resolve(LogicalCurveKey key, ResolvedCalculationContext context) =>
            throw new MarketDataException("curve_binding", "Logical curves are not used in this synthetic test.");
        public void RequireVisible(CurveKey key, ResolvedCalculationContext context)
        {
            if (!visible.Contains(key)) throw new MarketDataException("definition_pin", "Unexpected curve key.");
        }
    }

    private static CurveTopologyTenor[] MonthlyTenors(int year, int month, int count)
    {
        var tenors = new CurveTopologyTenor[count];
        var start = new DateOnly(year, month, 1);
        for (int t = 0; t < count; t++)
        {
            var next = start.AddMonths(1);
            tenors[t] = new CurveTopologyTenor(start, next);
            start = next;
        }
        return tenors;
    }

    private static CurveGridSlab EncodeDoubleSlab(CurveGridTopology topology, double?[] values)
    {
        int pts = topology.PointCount;
        var mask = new byte[(pts + 7) / 8];
        var scaled = new long[pts];
        for (int i = 0; i < pts; i++)
        {
            if (values[i] is not { } v) continue;
            mask[i >> 3] |= (byte)(1 << (i & 7));
            scaled[i] = (long)Math.Round(v * CurveGridSlabCodec.ScaleFactor, MidpointRounding.ToEven);
        }
        var payload = CurveGridSlabCodec.Encode(topology.NodeCount, topology.TenorCount, topology.LayoutSha256.AsSpan(), mask, scaled);
        return CurveGridSlabCodec.Decode(payload, topology.NodeCount, topology.TenorCount, topology.LayoutSha256.AsSpan());
    }

    // 1. CurveTopologyCodec round-trip, LayoutSha256 parity, cycle/invalid-parent/trailing-byte/duplicate refusals & CurveDagSoa checks.
    private static void CheckCurveTopologyCodecAndDagValidation()
    {
        // Deliberately place child index (0) BEFORE its parent index (2) to prove topological sort handles arbitrary node numbering.
        var tenors = MonthlyTenors(2027, 1, 3);
        var nodes = new CurveTopologyNode[]
        {
            new("PNODE_A1", 2, CurveDagOpCode.AddSpread),
            new("HUB_WEST", -1, CurveDagOpCode.DirectQuote),
            new("ZONE_A", 1, CurveDagOpCode.AddSpread),
            new("SCALED_A1", 2, CurveDagOpCode.MultiplyScale, 1_050_000L), // 1.05x Zone A + spread
            new("PNODE_SCALED_CHILD", 3, CurveDagOpCode.AddSpread)
        };

        var encoded = CurveTopologyCodec.EncodeWithDigest(nodes, tenors);
        var bytes = encoded.Payload.ToArray();

        // Exact header check: magic "OETRMT01", version 1, flags 0, nodeCount 5, tenorCount 3.
        Require(bytes.Length >= CurveTopologyCodec.HeaderLength, "topology payload shorter than header");
        Require(Encoding.ASCII.GetString(bytes, 0, 8) == "OETRMT01", "topology magic mismatch");
        Require(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4)) == 1u, "topology version mismatch");
        Require(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4)) == 0u, "topology flags mismatch");
        Require(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4)) == 5u, "topology nodeCount mismatch");
        Require(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20, 4)) == 3u, "topology tenorCount mismatch");

        // LayoutSha256 must match CurveGridSlabCodec.ComputeGridLayoutHash(payload) bit-for-bit.
        var slabHash = CurveGridSlabCodec.ComputeGridLayoutHash(bytes);
        var rawSha = SHA256.HashData(bytes);
        Require(encoded.LayoutSha256.AsSpan().SequenceEqual(slabHash), "LayoutSha256 mismatch vs CurveGridSlabCodec");
        Require(encoded.LayoutSha256.AsSpan().SequenceEqual(rawSha), "LayoutSha256 mismatch vs SHA256.HashData");

        // Round-trip decode with expectedLayoutSha256.
        var decoded = CurveTopologyCodec.Decode(bytes, slabHash);
        var built = CurveTopologyCodec.Build(nodes, tenors);
        Require(decoded.Payload.AsSpan().SequenceEqual(built.Payload.AsSpan()), "Build vs Decode payload mismatch");
        Require(decoded.LayoutSha256.AsSpan().SequenceEqual(built.LayoutSha256.AsSpan()), "Build vs Decode hash mismatch");
        Require(decoded.NodeCount == 5 && decoded.TenorCount == 3 && decoded.PointCount == 15, "decoded dimensions mismatch");
        Require(decoded.GetNodeIndex("HUB_WEST") == 1 && decoded.GetNodeIndex("SCALED_A1") == 3, "node lookup mismatch");
        Require(!decoded.TryGetNodeIndex("NO_SUCH_NODE", out _), "missing node lookup should return false");

        for (int n = 0; n < nodes.Length; n++)
        {
            Require(decoded.Nodes[n] == nodes[n], $"node {n} round-trip mismatch");
        }
        for (int t = 0; t < tenors.Length; t++)
        {
            Require(decoded.Tenors[t] == tenors[t], $"tenor {t} round-trip mismatch");
        }

        // Verify CurveDagSoa structure, forward eval and sparse incremental shock propagation.
        var dag = CurveDagSoa.FromTopology(decoded);
        Require(dag.PointCount == 15 && dag.TopoOrder.Length == 15 && dag.RevChildOffsets.Length == 16, "DAG SoA array lengths mismatch");

        // Verify every parent precedes its child in TopoOrder.
        for (int p = 0; p < dag.PointCount; p++)
        {
            var parent = dag.ParentPointIndex[p];
            if (parent >= 0)
            {
                Require(dag.PointTopoRank[parent] < dag.PointTopoRank[p], $"parent {parent} must precede child {p} in TopoOrder");
            }
        }

        // EvaluateForward with zero-allocation pre-allocated buffers.
        // Node 1 (HUB_WEST): 40, 42, 44
        // Node 2 (ZONE_A = HUB + spread): +2, +3, +4 -> 42, 45, 48
        // Node 0 (PNODE_A1 = ZONE_A + spread): -1.5, +0.5, -2.0 -> 40.5, 45.5, 46.0
        // Node 3 (SCALED_A1 = 1.05 * ZONE_A + spread): spread +1, +0, -0.5 -> 45.1, 47.25, 49.9
        // Node 4 (PNODE_SCALED_CHILD = SCALED_A1 + spread): +0.25, -0.25, +0.5 -> 45.35, 47.0, 50.4
        var rawQuotes = new double?[]
        {
            -1.5, 0.5, -2.0,   // node 0: PNODE_A1
            40.0, 42.0, 44.0,  // node 1: HUB_WEST
            2.0, 3.0, 4.0,     // node 2: ZONE_A
            1.0, 0.0, -0.5,    // node 3: SCALED_A1
            0.25, -0.25, 0.5   // node 4: PNODE_SCALED_CHILD
        };
        var slab = EncodeDoubleSlab(decoded, rawQuotes);
        var evalPrices = new double[dag.PointCount];
        var evalMask = new byte[(dag.PointCount + 7) / 8];
        dag.EvaluateForward(slab, evalPrices, evalMask);

        RequireClose(evalPrices[decoded.PointIndex(1, 0)], 40.0, 1e-12, 1e-12, "HUB_WEST t0");
        RequireClose(evalPrices[decoded.PointIndex(2, 0)], 42.0, 1e-12, 1e-12, "ZONE_A t0");
        RequireClose(evalPrices[decoded.PointIndex(0, 0)], 40.5, 1e-12, 1e-12, "PNODE_A1 t0");
        RequireClose(evalPrices[decoded.PointIndex(3, 0)], 45.1, 1e-12, 1e-12, "SCALED_A1 t0");
        RequireClose(evalPrices[decoded.PointIndex(4, 0)], 45.35, 1e-12, 1e-12, "PNODE_SCALED_CHILD t0");
        RequireClose(evalPrices[decoded.PointIndex(3, 1)], 47.25, 1e-12, 1e-12, "SCALED_A1 t1 (quoted 0 spread)");

        // Sparse shock propagation from HUB_WEST t0 with +2.0 shock -> affects HUB_WEST(2.0), ZONE_A(2.0), PNODE_A1(2.0), SCALED_A1(2.1), PNODE_SCALED_CHILD(2.1) — ONLY tenor 0!
        var scratch = new CurveDagShockScratch();
        var affected = dag.CollectAffectedPoints(decoded.PointIndex(1, 0), 2.0, scratch);
        Require(affected.Length == 5, $"expected 5 affected points for HUB_WEST t0, got {affected.Length}");
        var deltaByPt = new Dictionary<int, double>();
        foreach (var item in affected)
        {
            // Verify topological order (parent always before child).
            var parent = dag.ParentPointIndex[item.PointIndex];
            if (parent >= 0 && parent != item.PointIndex && deltaByPt.ContainsKey(parent))
                Require(dag.PointTopoRank[parent] < dag.PointTopoRank[item.PointIndex], "affected list must preserve parent-before-child topological order");
            deltaByPt[item.PointIndex] = item.Delta;
        }
        RequireClose(deltaByPt[decoded.PointIndex(1, 0)], 2.0, 1e-14, 1e-14, "shock HUB_WEST");
        RequireClose(deltaByPt[decoded.PointIndex(2, 0)], 2.0, 1e-14, 1e-14, "shock ZONE_A");
        RequireClose(deltaByPt[decoded.PointIndex(0, 0)], 2.0, 1e-14, 1e-14, "shock PNODE_A1");
        RequireClose(deltaByPt[decoded.PointIndex(3, 0)], 2.1, 1e-14, 1e-14, "shock SCALED_A1 (1.05 * 2.0)");
        RequireClose(deltaByPt[decoded.PointIndex(4, 0)], 2.1, 1e-14, 1e-14, "shock PNODE_SCALED_CHILD (1.05 * 2.0)");

        // Reuse scratch on a leaf node shock -> zero allocations, only 1 affected point.
        var leafPt = decoded.PointIndex(0, 2);
        var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        var leafAffected = dag.CollectAffectedPoints(leafPt, 0.5, scratch);
        var afterAlloc = GC.GetAllocatedBytesForCurrentThread();
        Require(leafAffected.Length == 1 && leafAffected[0].PointIndex == leafPt && leafAffected[0].Delta == 0.5, "leaf shock mismatch");
        Require(afterAlloc == beforeAlloc, $"leaf CollectAffectedPoints must allocate 0 bytes, allocated {afterAlloc - beforeAlloc}");

        // Strict encode refusals.
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("", -1, CurveDagOpCode.DirectQuote)], tenors), "curve_topology_node", "empty node code");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("   ", -1, CurveDagOpCode.DirectQuote)], tenors), "curve_topology_node", "whitespace node code");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote), new("A", -1, CurveDagOpCode.DirectQuote)], tenors), "curve_topology_duplicate_node", "duplicate node code");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", 1, CurveDagOpCode.DirectQuote), new("B", -1, CurveDagOpCode.DirectQuote)], tenors), "curve_topology_parent", "DirectQuote with parent != -1");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.AddSpread)], tenors), "curve_topology_parent", "AddSpread with parent == -1");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.MultiplyScale, 1_000_000L)], tenors), "curve_topology_parent", "MultiplyScale with parent == -1");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote), new("B", 5, CurveDagOpCode.AddSpread)], tenors), "curve_topology_parent", "out-of-range parent");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote), new("B", -2, CurveDagOpCode.AddSpread)], tenors), "curve_topology_parent", "negative parent < -1");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", 0, CurveDagOpCode.AddSpread)], tenors), "curve_topology_parent", "self-parent");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", 1, CurveDagOpCode.AddSpread), new("B", 0, CurveDagOpCode.AddSpread)], tenors), "curve_topology_cycle", "2-node cycle");
        ExpectMarketError(() => CurveTopologyCodec.Encode([
            new("ROOT", -1, CurveDagOpCode.DirectQuote),
            new("C1", 3, CurveDagOpCode.AddSpread),
            new("C2", 1, CurveDagOpCode.AddSpread),
            new("C3", 2, CurveDagOpCode.AddSpread)
        ], tenors), "curve_topology_cycle", "3-node cycle alongside valid root");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote), new("B", 0, CurveDagOpCode.MultiplyScale, null)], tenors), "curve_topology_scale", "MultiplyScale missing scale");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote), new("B", 0, CurveDagOpCode.MultiplyScale, 0L)], tenors), "curve_topology_scale", "MultiplyScale zero scale");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote, 1_000_000L)], tenors), "curve_topology_scale", "DirectQuote with scale");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote), new("B", 0, CurveDagOpCode.AddSpread, 1_000_000L)], tenors), "curve_topology_scale", "AddSpread with scale");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote)], [new(new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 1))]), "curve_topology_tenor", "zero-length tenor");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote)], [
            new(new DateOnly(2027, 1, 1), new DateOnly(2027, 2, 15)),
            new(new DateOnly(2027, 2, 1), new DateOnly(2027, 3, 1))
        ]), "curve_topology_tenor", "overlapping tenors");
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A", -1, CurveDagOpCode.DirectQuote)], tenors, flags: 1u), "curve_topology_header", "non-zero flags");

        // Strict decode refusals: trailing bytes, truncated, bad magic, wrong version, wrong hash, tampered cycle.
        var trailing = new byte[bytes.Length + 1];
        bytes.CopyTo(trailing, 0);
        ExpectMarketError(() => CurveTopologyCodec.Decode(trailing), "curve_topology_length", "trailing byte");
        ExpectMarketError(() => CurveTopologyCodec.Decode(bytes.AsSpan(0, bytes.Length - 1)), "curve_topology_length", "truncated payload");
        ExpectMarketError(() => CurveTopologyCodec.Decode(bytes.AsSpan(0, 10)), "curve_topology_length", "short header");

        var badMagic = (byte[])bytes.Clone();
        badMagic[7] = (byte)'9';
        ExpectMarketError(() => CurveTopologyCodec.Decode(badMagic), "curve_topology_magic", "bad magic");

        var badVersion = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badVersion.AsSpan(8, 4), 2u);
        ExpectMarketError(() => CurveTopologyCodec.Decode(badVersion), "curve_topology_header", "bad version");

        var wrongHash = new byte[32];
        ExpectMarketError(() => CurveTopologyCodec.Decode(bytes, wrongHash), "curve_topology_digest", "expected hash mismatch");
    }

    // 2. MarketSlabView missing_grid_mark (direct & ancestor), grid-hash mismatch, unsupported policy & portfolio validation refusals.
    private static void CheckMarketSlabViewAndPolicyRefusals()
    {
        var tenors = MonthlyTenors(2027, 1, 2);
        var topo = CurveTopologyCodec.Build(
        [
            new("HUB", -1, CurveDagOpCode.DirectQuote),
            new("ZONE", 0, CurveDagOpCode.AddSpread),
            new("PNODE_A", 1, CurveDagOpCode.AddSpread),
            new("PNODE_B", 1, CurveDagOpCode.AddSpread)
        ], tenors);
        var dag = CurveDagSoa.FromTopology(topo);

        // Slab where:
        // Tenor 0: HUB=40, ZONE=null (MISSING ANCESTOR!), PNODE_A=1.5 (quoted, but ancestor ZONE missing!), PNODE_B=0.0 (quoted zero, ancestor missing)
        // Tenor 1: HUB=41, ZONE=0.0 (quoted zero!), PNODE_A=0.0 (quoted zero!), PNODE_B=null (directly missing!)
        var slab = EncodeDoubleSlab(topo,
        [
            40.0, 41.0,  // HUB
            null, 0.0,   // ZONE
            1.5,  0.0,   // PNODE_A
            0.0,  null   // PNODE_B
        ]);

        var market = MarketSlabView.Create(slab, dag, [0.99, 0.98]);

        // Verify valid vs invalid propagation.
        Require(market.IsPointValid(topo.PointIndex(0, 0)), "HUB t0 should be valid");
        Require(!market.IsPointValid(topo.PointIndex(1, 0)), "ZONE t0 should be absent");
        Require(!market.IsPointValid(topo.PointIndex(2, 0)), "PNODE_A t0 must be invalid when ancestor ZONE t0 is absent!");
        Require(market.IsPointValid(topo.PointIndex(2, 1)), "PNODE_A t1 with quoted 0.0 spreads must be valid!");
        RequireClose(market.GetPrice(topo.PointIndex(2, 1)), 41.0, 1e-14, 1e-14, "PNODE_A t1 evaluated price");
        Require(!market.IsPointValid(topo.PointIndex(3, 1)), "PNODE_B t1 directly absent");

        ExpectMarketError(() => market.GetPrice(topo.PointIndex(2, 0)), "missing_grid_mark", "absent ancestor GetPrice");
        ExpectMarketError(() => market.GetPrice(topo.PointIndex(3, 1)), "missing_grid_mark", "absent leaf GetPrice");

        var book = MakeId(1);
        // Leg referencing PNODE_A t0 (whose ancestor ZONE t0 is absent) MUST fail with missing_grid_mark in Base PV & Ladder!
        var missingAncestorPortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount,
        [
            new FtrLegSpec(MakeId(10), book, topo.PointIndex(2, 0), topo.PointIndex(0, 0), 100.0, +1, FtrLegKind.LinearObligation)
        ]);
        ExpectMarketError(
            () => FtrSoaEngine.EvaluateBase(market, missingAncestorPortfolio, DeterministicBinary64.PolicyId),
            "missing_grid_mark",
            "EvaluateBase refuses absent ancestor");
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(market, missingAncestorPortfolio, [topo.PointIndex(0, 0)], 0.05, DeterministicBinary64.PolicyId),
            "missing_grid_mark",
            "CalculateBlackBoxLadder refuses absent ancestor");

        // Leg referencing directly absent PNODE_B t1 MUST fail with missing_grid_mark.
        var missingLeafPortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount,
        [
            new FtrLegSpec(MakeId(11), book, topo.PointIndex(3, 1), topo.PointIndex(2, 1), 100.0, +1, FtrLegKind.LinearObligation)
        ]);
        ExpectMarketError(
            () => FtrSoaEngine.EvaluateBase(market, missingLeafPortfolio, DeterministicBinary64.PolicyId),
            "missing_grid_mark",
            "EvaluateBase refuses absent leaf");

        // Valid leg on tenor 1 (PNODE_A t1 - HUB t1, both valid with quoted zero spreads) succeeds!
        var validPortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount,
        [
            new FtrLegSpec(MakeId(12), book, topo.PointIndex(2, 1), topo.PointIndex(0, 1), 100.0, +1, FtrLegKind.LinearObligation)
        ]);
        var baseOk = FtrSoaEngine.EvaluateBase(market, validPortfolio, DeterministicBinary64.PolicyId);
        RequireClose(baseOk.BookBasePv[0], 0.0, 1e-14, 1e-14, "valid quoted-zero spread PV");

        // Shocking an absent point on a valid portfolio MUST refuse with missing_grid_mark.
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(market, validPortfolio, [topo.PointIndex(1, 0)], 0.05, DeterministicBinary64.PolicyId),
            "missing_grid_mark",
            "shocking absent point refused");

        // Grid-hash mismatch refusal on MarketSlabView.Create.
        var otherTopo = CurveTopologyCodec.Build(
        [
            new("HUB_OTHER", -1, CurveDagOpCode.DirectQuote),
            new("ZONE", 0, CurveDagOpCode.AddSpread),
            new("PNODE_A", 1, CurveDagOpCode.AddSpread),
            new("PNODE_B", 1, CurveDagOpCode.AddSpread)
        ], tenors);
        var otherDag = CurveDagSoa.FromTopology(otherTopo);
        ExpectMarketError(
            () => MarketSlabView.Create(slab, otherDag, [0.99, 0.98]),
            "curve_grid_slab_grid_hash",
            "grid hash mismatch");

        // Discount factor refusals.
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99]), "discount_factors", "wrong discount length");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, 0.0]), "discount_factors", "zero discount factor");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, -0.5]), "discount_factors", "negative discount factor");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [double.NaN, 0.98]), "numeric_overflow", "NaN discount factor");

        // Unsupported numerical policy refusals (NEVER silently default!).
        ExpectMarketError(
            () => FtrSoaEngine.EvaluateBase(market, validPortfolio, RiskEngine.ExactNumericalPolicy),
            "unsupported_numerical_policy",
            "EvaluateBase refuses exact policy");
        ExpectMarketError(
            () => FtrSoaEngine.EvaluateBase(market, validPortfolio, ""),
            "unsupported_numerical_policy",
            "EvaluateBase refuses empty policy");
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(market, validPortfolio, [topo.PointIndex(0, 1)], 0.05, "unknown_v1"),
            "unsupported_numerical_policy",
            "CalculateBlackBoxLadder refuses unknown policy");
        ExpectMarketError(
            () => FtrSoaEngine.CalculateLinearAcceleratedLadder(market, validPortfolio, [topo.PointIndex(0, 1)], 0.05, "unknown_v1"),
            "unsupported_numerical_policy",
            "CalculateLinearAcceleratedLadder refuses unknown policy");

        // Bump size, duplicate shocked point, parallelism, and portfolio construction refusals.
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(market, validPortfolio, [topo.PointIndex(0, 1)], 0.0, DeterministicBinary64.PolicyId),
            "numeric_division",
            "zero bump size");
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(market, validPortfolio, [topo.PointIndex(0, 1), topo.PointIndex(0, 1)], 0.05, DeterministicBinary64.PolicyId),
            "duplicate_shock_point",
            "duplicate shocked point");
        ExpectMarketError(
            () => FtrSoaEngine.EvaluateBase(market, validPortfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 0),
            "risk_policy",
            "parallelism < 1");

        // PortfolioSoa validation refusals.
        ExpectMarketError(
            () => PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [new FtrLegSpec(MakeId(20), book, topo.PointIndex(2, 0), topo.PointIndex(2, 1), 10.0, +1, FtrLegKind.LinearObligation)]),
            "portfolio_tenor_mismatch",
            "cross-tenor spread refused");
        ExpectMarketError(
            () => PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [new FtrLegSpec(MakeId(21), book, topo.PointIndex(2, 1), -1, 10.0, 0, FtrLegKind.LinearObligation)]),
            "portfolio_leg_sign",
            "zero sign refused");
        ExpectMarketError(
            () => PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [
                new FtrLegSpec(MakeId(22), book, topo.PointIndex(2, 1), -1, 10.0, +1, FtrLegKind.LinearObligation),
                new FtrLegSpec(MakeId(22), book, topo.PointIndex(0, 1), -1, 10.0, +1, FtrLegKind.LinearObligation)
            ]),
            "duplicate_leg_id",
            "duplicate leg id refused");
        ExpectMarketError(
            () => PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [new FtrLegSpec(MakeId(23), book, topo.PointIndex(2, 1), -1, 10.0, +1, FtrLegKind.KirkSpreadOption, 0)]),
            "spread_option_inputs",
            "Kirk single-node outright refused");
    }

    // 3. Independent end-to-end oracle reconciliation against OpenETRM's RiskEngine.CalculateExact,
    //    RiskEngine.CalculateBinary64, and independent 30-digit LatticeDecimal closed-form formulas.
    private static void CheckIndependentEndToEndOracleAgainstRiskEngine()
    {
        // Part A: Multi-hub/zone/pnode linear FTR obligations (+1 PJM & -1 NYISO, cross-hub, intra-hub, outright)
        // reconciled directly against RiskEngine.CalculateExact AND RiskEngine.CalculateBinary64!
        ReconcileLinearFtrPortfolioAgainstRiskEngine();

        // Part B: Kirk spread options reconciled directly against HeatRateCallInstrument in RiskEngine.CalculateExact & CalculateBinary64!
        ReconcileKirkSpreadAgainstHeatRateCallRiskEngine();

        // Part C: Mixed linear + Bachelier (Call/Put, negative/positive spread, +1/-1 sign) + Kirk reconciled
        // against independent 30-digit LatticeDecimal closed-form oracle!
        ReconcileMixedPortfolioAgainstIndependentLatticeOracle();
    }

    private static void ReconcileLinearFtrPortfolioAgainstRiskEngine()
    {
        var rev = new DefinitionRevision(MakeId(100), MakeId(101));
        var refRev = new ReferenceRevision(MakeId(102), MakeId(103));
        ReferenceKey R(string code) => new(refRev, code);
        CurveKey C(string code) => new(rev, code);
        var at = new DateTimeOffset(2027, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var usd = R("USD");
        var qty = new QuantitySpecification(R("MWh"), R("power"), R("energy"), R("MWh"), R("energy"));
        var one = ExactDecimal.Parse("1");
        var negOne = ExactDecimal.Parse("-1");
        var outQ = new QuoteSpecification(R("power_out"), QuoteKind.Outright, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.0001"), ExactDecimal.Parse("-1000"), ExactDecimal.Parse("5000"));
        var basQ = new QuoteSpecification(R("power_bas"), QuoteKind.Basis, usd, qty.Key, one, ExactDecimal.Parse("0.01"), ExactDecimal.Parse("0.0001"), ExactDecimal.Parse("-1000"), ExactDecimal.Parse("5000"));

        const int months = 3;
        var tenors = MonthlyTenors(2027, 3, months);
        // Topology:
        // 0: HUB_A (Direct)
        // 1: HUB_B (Direct)
        // 2: ZONE_A1 (Add, parent=0)
        // 3: ZONE_B1 (Add, parent=1)
        // 4: PNODE_A1_1 (Add, parent=2)
        // 5: PNODE_A1_2 (Add, parent=2)
        // 6: PNODE_B1_1 (Add, parent=3)
        // 7: PNODE_B1_2 (Add, parent=3)
        var topoNodes = new CurveTopologyNode[]
        {
            new("HUB_A", -1, CurveDagOpCode.DirectQuote),
            new("HUB_B", -1, CurveDagOpCode.DirectQuote),
            new("ZONE_A1", 0, CurveDagOpCode.AddSpread),
            new("ZONE_B1", 1, CurveDagOpCode.AddSpread),
            new("PNODE_A1_1", 2, CurveDagOpCode.AddSpread),
            new("PNODE_A1_2", 2, CurveDagOpCode.AddSpread),
            new("PNODE_B1_1", 3, CurveDagOpCode.AddSpread),
            new("PNODE_B1_2", 3, CurveDagOpCode.AddSpread)
        };
        var topology = CurveTopologyCodec.Build(topoNodes, tenors);
        var dag = CurveDagSoa.FromTopology(topology);

        // Exact decimal quotes for every (node, month)
        double[,] quotes =
        {
            { 42.50, 45.25, 48.00 }, // HUB_A
            { 38.75, 40.50, 43.25 }, // HUB_B
            {  1.25,  1.50, -0.75 }, // ZONE_A1 basis
            { -1.10,  0.80,  1.40 }, // ZONE_B1 basis
            {  2.30, -1.20,  3.10 }, // PNODE_A1_1 basis
            { -3.40,  0.60, -1.80 }, // PNODE_A1_2 basis
            {  0.90,  2.40, -2.50 }, // PNODE_B1_1 basis
            { -0.50, -3.10,  1.95 }  // PNODE_B1_2 basis
        };
        var slabValues = new double?[topology.PointCount];
        for (int n = 0; n < topology.NodeCount; n++)
            for (int t = 0; t < months; t++)
                slabValues[topology.PointIndex(n, t)] = quotes[n, t];
        var slab = EncodeDoubleSlab(topology, slabValues);

        const double dfConst = 0.985;
        var market = MarketSlabView.Create(slab, dag, [dfConst, dfConst, dfConst]);

        // Build exact matching OpenETRM CurveModel & MarketSnapshot.
        int nextId = 1000;
        var contracts = new List<MarketContract>();
        var curves = new List<Curve>();
        var series = new List<MarketSeries>();
        var selections = new List<SelectedObservation>();

        var nodeOutCks = new ContractKey[topology.NodeCount][];
        var nodeOutMcs = new MarketContract[topology.NodeCount][];
        var nodeOutSks = new SeriesKey[topology.NodeCount][];
        var nodeOutCurves = new CurveKey[topology.NodeCount];
        var nodeQuoteCurve = new CurveKey[topology.NodeCount];
        var nodeQuoteCks = new ContractKey[topology.NodeCount][];
        var nodeQuoteSpec = new QuoteSpecification[topology.NodeCount];

        for (int n = 0; n < topology.NodeCount; n++)
        {
            var code = topoNodes[n].Code;
            var parent = topoNodes[n].ParentNodeIndex;
            nodeOutCks[n] = new ContractKey[months];
            nodeOutMcs[n] = new MarketContract[months];
            nodeOutSks[n] = new SeriesKey[months];
            nodeQuoteCks[n] = new ContractKey[months];

            if (parent < 0)
            {
                for (int m = 0; m < months; m++)
                {
                    var from = tenors[m].StartDate;
                    var to = tenors[m].EndDate;
                    var exp = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                    var ck = new ContractKey(rev, MakeId(nextId++));
                    var mc = new MarketContract(ck, ContractKind.Forward, from, to, exp, null);
                    var sk = new SeriesKey(rev, MakeId(nextId++));
                    nodeOutCks[n][m] = ck;
                    nodeOutMcs[n][m] = mc;
                    nodeOutSks[n][m] = sk;
                    nodeQuoteCks[n][m] = ck;
                    contracts.Add(mc);
                    series.Add(new MarketSeries(sk, ck, outQ.Key, null));
                    selections.Add(new SelectedObservation(new InputKey(sk, InputUse.Variable),
                        new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++)), sk, R("src"),
                            ObservationRole.TraderMark, PublicationState.Final, at,
                            ExactDecimal.Parse(quotes[n, m].ToString("F6", CultureInfo.InvariantCulture)))));
                }
                var c = new Curve(C(code), outQ.Key, R(code), R("peak"), new(SettlementKind.Index, R($"idx_{code}"), null),
                    CurveRule.Direct, [.. nodeOutCks[n]], [], ObservationRole.TraderMark, R("src"), null);
                curves.Add(c);
                nodeOutCurves[n] = c.Key;
                nodeQuoteCurve[n] = c.Key;
                nodeQuoteSpec[n] = outQ;
            }
            else
            {
                var pMaps = new ConstituentMapping[months];
                var bMaps = new ConstituentMapping[months];
                for (int m = 0; m < months; m++)
                {
                    var from = tenors[m].StartDate;
                    var to = tenors[m].EndDate;
                    var exp = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                    var bck = new ContractKey(rev, MakeId(nextId++));
                    var ock = new ContractKey(rev, MakeId(nextId++));
                    var bmc = new MarketContract(bck, ContractKind.Forward, from, to, exp, null);
                    var omc = new MarketContract(ock, ContractKind.Forward, from, to, exp, null);
                    var bsk = new SeriesKey(rev, MakeId(nextId++));
                    var osk = new SeriesKey(rev, MakeId(nextId++));
                    nodeQuoteCks[n][m] = bck;
                    nodeOutCks[n][m] = ock;
                    nodeOutMcs[n][m] = omc;
                    nodeOutSks[n][m] = osk;
                    contracts.Add(bmc);
                    contracts.Add(omc);
                    series.Add(new MarketSeries(bsk, bck, basQ.Key, null));
                    series.Add(new MarketSeries(osk, ock, outQ.Key, null));
                    selections.Add(new SelectedObservation(new InputKey(bsk, InputUse.Variable),
                        new MarketObservation(new ObservationKey(rev.CatalogId, MakeId(nextId++)), bsk, R("src"),
                            ObservationRole.TraderMark, PublicationState.Final, at,
                            ExactDecimal.Parse(quotes[n, m].ToString("F6", CultureInfo.InvariantCulture)))));
                    pMaps[m] = new ConstituentMapping(ock, nodeOutCks[parent][m]);
                    bMaps[m] = new ConstituentMapping(ock, bck);
                }
                var cBas = new Curve(C($"{code}_bas"), basQ.Key, R(code), R("peak"),
                    new(SettlementKind.IndexDifference, R($"idx_{code}"), R($"idx_{topoNodes[parent].Code}")),
                    CurveRule.Direct, [.. nodeQuoteCks[n]], [], ObservationRole.TraderMark, R("src"), null);
                var cOut = new Curve(C(code), outQ.Key, R(code), R("peak"),
                    new(SettlementKind.Index, R($"idx_{code}"), null), CurveRule.Add, [.. nodeOutCks[n]],
                    [new CurveInput(InputSlot.Base, nodeOutCurves[parent], SourceExpiryRule.RequireLive, [.. pMaps]),
                     new CurveInput(InputSlot.Spread, cBas.Key, SourceExpiryRule.RequireLive, [.. bMaps])], null, null, null);
                curves.Add(cBas);
                curves.Add(cOut);
                nodeOutCurves[n] = cOut.Key;
                nodeQuoteCurve[n] = cBas.Key;
                nodeQuoteSpec[n] = basQ;
            }
        }

        var model = new CurveModel(rev, refRev, [qty], [outQ, basQ], [.. contracts], [.. curves], [], [], [.. series]);
        var snapshot = new MarketSnapshot(MakeId(999), rev, at, at, InputSelectionPolicy.ExactPinnedFinalObservationsNoAgeFiltering, [.. selections]);

        var cal = new CalendarDefinition(R("cal"), new(2026, 1, 1), new(2029, 1, 1), 0, [], CalendarDefinition.Implementation);
        var floatCal = SideCalendarPolicy.UseOne(cal, true, true, true);
        var fixedCal = SideCalendarPolicy.UseOne(cal, true, false, true);
        var unitQty = new Quantity(one, qty.Key);
        var books = new[] { MakeId(5001), MakeId(5002), MakeId(5003) };

        // Define 18 legs covering PJM (+1), NYISO (-1), negative scale (short), intra-hub, cross-hub, and outright single-node across 3 books & 3 tenors.
        var legDefs = new (int BookIdx, int SinkNode, int SrcNode, int Month, double Scale, sbyte Sign)[]
        {
            (0, 4, 5, 0,  250.0, +1), // intra-hub A, PJM +1
            (0, 4, 6, 0,  180.0, +1), // cross-hub A-B, PJM +1
            (0, 6, 7, 1,  320.0, -1), // intra-hub B, NYISO -1
            (0, 7, 4, 2, -150.0, -1), // cross-hub short, NYISO -1
            (0, 4, -1, 1, 100.0, +1), // single-node outright
            (1, 5, 6, 0,  400.0, +1),
            (1, 5, 4, 1,  220.0, -1), // intra-hub A, NYISO -1
            (1, 6, 5, 2,  175.5, +1),
            (1, 2, 3, 0,  310.0, +1), // zone-to-zone
            (1, 7, -1, 2, -90.0, -1), // single-node short NYISO sign
            (2, 4, 7, 0,  512.0, -1),
            (2, 5, 7, 1, -240.0, +1),
            (2, 6, 4, 2,  195.25, +1),
            (2, 4, 5, 2,  450.0, +1), // intra-hub A
            (2, 0, 1, 1,  600.0, +1), // hub-to-hub
            (0, 5, 7, 1,  125.0, +1),
            (1, 4, 6, 2, -275.0, +1),
            (2, 7, 6, 0,  160.0, -1)  // intra-hub B
        };

        var soaLegs = new FtrLegSpec[legDefs.Length];
        var instruments = new List<Instrument>();
        var positions = new List<RiskPosition>();
        var requests = new HashSet<CurveRequest>();

        FloatingSide MakeFloatingSide(int node, int m)
        {
            var req = new CurveRequest(nodeOutCurves[node], nodeOutCks[node][m]);
            requests.Add(req);
            var idx = R($"idx_{topoNodes[node].Code}");
            var from = tenors[m].StartDate;
            var to = tenors[m].EndDate;
            var fixAt = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            var payAt = new DateTimeOffset(to.AddDays(15).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            return new FloatingSide(MakeId(nextId++), PriceSettlementSelection.CurveTarget(idx), outQ, unitQty,
                from, to, [new(idx, outQ.Key, from, to, fixAt, nodeOutSks[node][m], R("src"), IndexFixing.SupportedImplementation)],
                payAt, FloatingAveraging.MonthlyIndexPrice, [new(req, nodeOutMcs[node][m])], FloatingSide.IndexedImplementation, floatCal);
        }

        for (int i = 0; i < legDefs.Length; i++)
        {
            var d = legDefs[i];
            int sinkPt = topology.PointIndex(d.SinkNode, d.Month);
            int srcPt = d.SrcNode >= 0 ? topology.PointIndex(d.SrcNode, d.Month) : -1;
            soaLegs[i] = new FtrLegSpec(MakeId(8000 + i), books[d.BookIdx], sinkPt, srcPt, d.Scale, d.Sign, FtrLegKind.LinearObligation);

            // FinancialSwapInstrument requires [firstSide (Fixed or Floating), secondSide (Floating)] with opposite unit coefficients and positive position quantity.
            var effectiveSign = (d.Scale < 0.0 ? -1 : 1) * d.Sign;
            var absScale = Math.Abs(d.Scale);
            var sinkSide = MakeFloatingSide(d.SinkNode, d.Month);
            Side firstSide;
            if (d.SrcNode >= 0)
            {
                firstSide = MakeFloatingSide(d.SrcNode, d.Month);
            }
            else
            {
                var from = tenors[d.Month].StartDate;
                var to = tenors[d.Month].EndDate;
                var payAt = new DateTimeOffset(to.AddDays(15).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                firstSide = new FixedSide(MakeId(nextId++), new UnitPrice(default, outQ), unitQty, from, to, payAt, FixedSide.Implementation, outQ, fixedCal);
            }
            var firstCoeff = effectiveSign > 0 ? negOne : one;
            var sinkCoeff = effectiveSign > 0 ? one : negOne;
            var inst = new FinancialSwapInstrument(MakeId(nextId++), [new SideMembership(firstSide, firstCoeff), new SideMembership(sinkSide, sinkCoeff)],
                FinancialSwapInstrument.Implementation, discounting: true);
            instruments.Add(inst);
            var posQty = new Quantity(ExactDecimal.Parse(absScale.ToString("F6", CultureInfo.InvariantCulture)), qty.Key);
            positions.Add(new RiskPosition(MakeId(nextId++), MakeId(nextId++), books[d.BookIdx], inst.Id, posQty,
                new UnitMoney(new Money(default, usd), qty.Key), new Money(default, usd)));
        }

        var portfolioSoa = PortfolioSoa.Build(topology.NodeCount, topology.TenorCount, soaLegs);
        var setup = new ValuationSetup(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty,
            new ExplicitDiscounting(ExactDecimal.Parse(dfConst.ToString("F6", CultureInfo.InvariantCulture)), DiscountFactorSource.Explicit));
        var valPortfolio = new ValuationPortfolio([.. instruments], [.. positions], setup);
        var ctx = new ResolvedCalculationContext(MakeId(700), "p48d-oracle", at, at, at, at);
        var reqArr = requests.ToImmutableArray();
        var exported = model.Compile(snapshot, reqArr, false, ctx);
        var roots = reqArr.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray();
        var plan = ConnectedCurves.Compile(exported.Definitions, roots, ctx,
            new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
        var valuation = ConnectedValuation.Prepare(ConnectedScenario.Base(plan), snapshot);
        var bindings = reqArr.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]);
        var authority = model.Build(snapshot, []);
        var prepared = RiskEngine.PrepareConnected(valuation, bindings, [valPortfolio], authority);

        // Shock EVERY single one of the 24 curve points (8 nodes x 3 months) in BOTH engines!
        const double bumpSize = 0.05;
        var exactBumpDec = ExactDecimal.Parse("0.05");
        var shockedPoints = new int[topology.PointCount];
        var riskBumps = ImmutableArray.CreateBuilder<ConnectedRiskBump>(topology.PointCount);
        for (int n = 0; n < topology.NodeCount; n++)
        {
            for (int m = 0; m < months; m++)
            {
                int pt = topology.PointIndex(n, m);
                shockedPoints[pt] = pt;
                riskBumps.Add(new ConnectedRiskBump(
                    CurveShockCoordinate.MarketQuote,
                    new ContractCurveTarget(nodeQuoteCurve[n], nodeQuoteCks[n][m]),
                    PriceUnit.FromQuote(nodeQuoteSpec[n]),
                    exactBumpDec,
                    ConnectedRiskBump.Convention));
            }
        }

        var exactRun = RiskEngine.CalculateExact(prepared, riskBumps.ToImmutable(), RiskEngine.ExactNumericalPolicy, detail: RiskDetail.Books);
        var bin64Run = RiskEngine.CalculateBinary64(prepared, riskBumps.ToImmutable(), DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2);
        var soaBlackBox = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolioSoa, shockedPoints, bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 2);
        var soaAccel = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, portfolioSoa, bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 2);

        var eGroup = exactRun.Groups[0];
        var bGroup = bin64Run.Groups[0];
        Require(soaBlackBox.BookIds.Length == eGroup.BaseValues.Length && soaBlackBox.BookIds.Length == 3, "book count mismatch");

        for (int b = 0; b < 3; b++)
        {
            Require(soaBlackBox.BookIds[b] == eGroup.BaseValues[b].BookId, $"book {b} canonical ordering mismatch");
            var exactBase = DeterministicBinary64.FromRatio(eGroup.BaseValues[b].Value.Ratio);
            RequireClose(soaBlackBox.BookBasePv[b], exactBase, 1e-9, 1e-12, $"SoA BlackBox Base PV vs CalculateExact book {b}");
            RequireClose(soaBlackBox.BookBasePv[b], bGroup.BaseValues[b].Value, 1e-9, 1e-12, $"SoA BlackBox Base PV vs CalculateBinary64 book {b}");
            Require(BitConverter.DoubleToInt64Bits(soaAccel.BookBasePv[b]) == BitConverter.DoubleToInt64Bits(soaBlackBox.BookBasePv[b]),
                $"SoA Accel Base PV must be bit-identical to BlackBox book {b}");
        }

        for (int f = 0; f < shockedPoints.Length; f++)
        {
            var ef = eGroup.Factors[f];
            var bf = bGroup.Factors[f];
            for (int b = 0; b < 3; b++)
            {
                var exactDelta = DeterministicBinary64.FromRatio(ef.Totals[b].Values.Delta.Value.Ratio);
                var binDelta = bf.Totals[b].Diagnostic.Delta;
                var bbDelta = soaBlackBox.GetDelta(f, b);
                var acDelta = soaAccel.GetDelta(f, b);
                var bbGamma = soaBlackBox.GetGamma(f, b);
                var acGamma = soaAccel.GetGamma(f, b);

                RequireClose(bbDelta, exactDelta, 1e-8, 1e-10, $"Factor {f} Book {b} BlackBox Delta vs CalculateExact");
                RequireClose(bbDelta, binDelta, 1e-8, 1e-10, $"Factor {f} Book {b} BlackBox Delta vs CalculateBinary64");
                RequireClose(acDelta, exactDelta, 1e-9, 1e-12, $"Factor {f} Book {b} Accel Delta vs CalculateExact");
                RequireClose(bbGamma, 0.0, 1e-7, 1e-10, $"Factor {f} Book {b} BlackBox Linear Gamma");
                Require(acGamma == 0.0, $"Factor {f} Book {b} Accel Linear Gamma must be exact 0.0");
            }
        }
    }

    private static void ReconcileKirkSpreadAgainstHeatRateCallRiskEngine()
    {
        // Use HeatRateCallChecks.Strip directly as independent RiskEngine.CalculateExact / CalculateBinary64 oracle!
        var strip = new HeatRateCallChecks.Strip();
        var hrco = strip.Instrument();
        var hrcoPortfolio = strip.Portfolio(hrco, "25");
        var ctx = new ResolvedCalculationContext(MakeId(750), "p48d-hrco", strip.Snapshot.ValuationAt, strip.Snapshot.ValuationAt, strip.Snapshot.MarketCutoff, strip.Snapshot.ValuationAt);
        ImmutableArray<CurveRequest> reqs = [strip.Power, strip.Fuel];
        var exported = strip.Model.Compile(strip.Snapshot, reqs, false, ctx);
        var roots = reqs.Select(r => exported.Points[(r, InputUse.Variable)]).ToImmutableArray();
        var plan = ConnectedCurves.Compile(exported.Definitions, roots, ctx,
            new SimpleBindingResolver(exported.Definitions.Select(d => d.Key).ToHashSet()));
        var val = ConnectedValuation.Prepare(ConnectedScenario.Base(plan), strip.Snapshot);
        var bindings = reqs.ToImmutableDictionary(r => r, r => exported.Points[(r, InputUse.Variable)]);
        var authority = strip.Model.Build(strip.Snapshot, []);
        var prepared = RiskEngine.PrepareConnected(val, bindings, [hrcoPortfolio], authority);
        var bumpDec = ExactDecimal.Parse("0.25");
        var riskBumps = prepared.Factors
            .Select(f => new ConnectedRiskBump(CurveShockCoordinate.MarketQuote, new ContractCurveTarget(f.Curves[0], f.Contract), f.Unit, bumpDec, ConnectedRiskBump.Convention))
            .ToImmutableArray();

        var exactHrco = RiskEngine.CalculateExact(prepared, riskBumps, RiskEngine.ExactNumericalPolicy, detail: RiskDetail.Books);
        var binHrco = RiskEngine.CalculateBinary64(prepared, riskBumps, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2);

        // Extract exact inputs from HeatRateCallChecks.Strip and map into CurveTopologyCodec + MarketSlabView + PortfolioSoa:
        // Node 0: POWER (DirectQuote)
        // Node 1: FUEL (DirectQuote)
        // Node 2: SCALED_FUEL (MultiplyScale parent=1, scale = heatRate * 1e6, quote = 0.0)
        var callTerms = hrco.CallSide.CallTerms;
        double heatRate = DeterministicBinary64.FromExact(callTerms.HeatRate.Value);
        double strike = DeterministicBinary64.FromExact(callTerms.Strike.Value);
        long heatRateI64E6 = (long)Math.Round(heatRate * 1_000_000.0, MidpointRounding.ToEven);
        var tenors = new[] { new CurveTopologyTenor(new DateOnly(2041, 1, 1), new DateOnly(2041, 2, 1)) };
        var topo = CurveTopologyCodec.Build(
        [
            new("POWER", -1, CurveDagOpCode.DirectQuote),
            new("FUEL", -1, CurveDagOpCode.DirectQuote),
            new("SCALED_FUEL", 1, CurveDagOpCode.MultiplyScale, heatRateI64E6)
        ], tenors);
        var dag = CurveDagSoa.FromTopology(topo);

        var powerPrice = DeterministicBinary64.FromExact(prepared.Market.Price(strip.Power, default).ToUnitPriceExact().Value);
        var fuelPrice = DeterministicBinary64.FromExact(prepared.Market.Price(strip.Fuel, default).ToUnitPriceExact().Value);
        var slab = EncodeDoubleSlab(topo, [powerPrice, fuelPrice, 0.0]);

        var exList = callTerms.Exercises;
        var markMap = strip.Marks.Buckets.ToDictionary(m => m.Bucket);
        const double discount = 0.99;
        double ticksPerYear = 365.0 * TimeSpan.TicksPerDay;
        var taus = new double[exList.Length];
        var strikes = new double[exList.Length];
        var rights = new OptionRight[exList.Length];
        var longVols = new double[exList.Length];
        var shortVols = new double[exList.Length];
        var corrs = new double[exList.Length];
        var legs = new FtrLegSpec[exList.Length];
        var bookId = hrcoPortfolio.Positions[0].BookId;
        double tradeQty = 25.0;

        for (int i = 0; i < exList.Length; i++)
        {
            var ex = exList[i];
            var mark = markMap[ex.MarkBucket];
            taus[i] = (ex.ExerciseAt - strip.Snapshot.ValuationAt).Ticks / ticksPerYear;
            strikes[i] = strike;
            rights[i] = OptionRight.Call;
            longVols[i] = DeterministicBinary64.FromRatio(prepared.Market.Volatility(mark.PowerVolatility));
            shortVols[i] = DeterministicBinary64.FromRatio(prepared.Market.Volatility(mark.FuelVolatility));
            corrs[i] = double.Parse(mark.Correlation, CultureInfo.InvariantCulture);
            double energyPerUnit = DeterministicBinary64.FromExact(ex.EnergyPerUnit);
            legs[i] = new FtrLegSpec(MakeId(9000 + i), bookId, topo.PointIndex(0, 0), topo.PointIndex(2, 0),
                tradeQty * energyPerUnit, +1, FtrLegKind.KirkSpreadOption, i);
        }

        var market = MarketSlabView.Create(slab, dag, [discount],
            taus: taus, strikes: strikes, optionRights: rights,
            kirkLongVols: longVols, kirkShortVols: shortVols, kirkCorrelations: corrs);
        var portfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, legs);

        var soaRun = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, [topo.PointIndex(0, 0), topo.PointIndex(1, 0)],
            0.25, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 2);

        RequireClose(soaRun.BookBasePv[0], DeterministicBinary64.FromRatio(exactHrco.Groups[0].BaseValues[0].Value.Ratio),
            1e-9, 1e-11, "Kirk HRCO Base PV vs CalculateExact");
        RequireClose(soaRun.BookBasePv[0], binHrco.Groups[0].BaseValues[0].Value,
            1e-9, 1e-11, "Kirk HRCO Base PV vs CalculateBinary64");

        // Match power and fuel factors by curve key.
        for (int k = 0; k < riskBumps.Length; k++)
        {
            var targetCurve = ((ContractCurveTarget)riskBumps[k].Target).Curve;
            int soaSlot = targetCurve == strip.Power.Curve ? 0 : 1;
            var et = exactHrco.Groups[0].Factors[k].Totals[0].Values;
            var bt = binHrco.Groups[0].Factors[k].Totals[0].Diagnostic;
            RequireClose(soaRun.GetDelta(soaSlot, 0), DeterministicBinary64.FromRatio(et.Delta.Value.Ratio), 1e-8, 1e-9, $"Kirk HRCO factor {soaSlot} Delta vs Exact");
            RequireClose(soaRun.GetDelta(soaSlot, 0), bt.Delta, 1e-8, 1e-9, $"Kirk HRCO factor {soaSlot} Delta vs Binary64");
            RequireClose(soaRun.GetGamma(soaSlot, 0), DeterministicBinary64.FromRatio(et.Gamma.Value.Ratio), 1e-6, 1e-7, $"Kirk HRCO factor {soaSlot} Gamma vs Exact");
            RequireClose(soaRun.GetGamma(soaSlot, 0), bt.Gamma, 1e-6, 1e-7, $"Kirk HRCO factor {soaSlot} Gamma vs Binary64");
        }
    }

    private static (double Price, double DeltaSpread, double GammaSpread) BachelierClosedFormLatticeOracle(
        OptionRight right, double spread, double strike, double vol, double tau, double df)
    {
        var invSqrt2Pi = LatticeDecimal.Parse("0.398942280401432677939946059934");
        var half = LatticeDecimal.Parse("-0.5");
        var f = LatticeDecimal.Parse(spread.ToString("R", CultureInfo.InvariantCulture));
        var k = LatticeDecimal.Parse(strike.ToString("R", CultureInfo.InvariantCulture));
        var v = LatticeDecimal.Parse(vol.ToString("R", CultureInfo.InvariantCulture));
        var t = LatticeDecimal.Parse(tau.ToString("R", CultureInfo.InvariantCulture));
        var d = LatticeDecimal.Parse(df.ToString("R", CultureInfo.InvariantCulture));
        var stdDev = v * t.Sqrt();
        var signedM = right == OptionRight.Call ? f - k : k - f;
        var z = signedM / stdDev;
        var cdf = NormalDistribution.Cdf(z);
        var pdf = invSqrt2Pi * (half * z * z).Exp();
        var price = d * (signedM * cdf + stdDev * pdf);
        var zero = LatticeDecimal.Parse("0");
        var delta = right == OptionRight.Call ? d * cdf : zero - d * cdf;
        var gamma = d * pdf / stdDev;
        return (
            double.Parse(price.ToString(), CultureInfo.InvariantCulture),
            double.Parse(delta.ToString(), CultureInfo.InvariantCulture),
            double.Parse(gamma.ToString(), CultureInfo.InvariantCulture));
    }

    private static void ReconcileMixedPortfolioAgainstIndependentLatticeOracle()
    {
        var tenors = MonthlyTenors(2027, 6, 1);
        var topo = CurveTopologyCodec.Build(
        [
            new("HUB_1", -1, CurveDagOpCode.DirectQuote),
            new("NODE_A", 0, CurveDagOpCode.AddSpread),
            new("NODE_B", 0, CurveDagOpCode.AddSpread),
            new("HUB_2", -1, CurveDagOpCode.DirectQuote),
            new("NODE_C", 3, CurveDagOpCode.AddSpread)
        ], tenors);
        var dag = CurveDagSoa.FromTopology(topo);
        // HUB_1=50, NODE_A=50+(-4)=46, NODE_B=50+6=56, HUB_2=35, NODE_C=35+2=37
        var slab = EncodeDoubleSlab(topo, [50.0, -4.0, 6.0, 35.0, 2.0]);
        double df = 0.97;

        // 3 Bachelier options (negative spread Call, NYISO -1 Put, positive spread Call)
        double[] spreadVols = [12.0, 9.5, 8.0];
        double[] taus = [0.5, 0.75, 0.25];
        double[] strikes = [-5.0, 2.0, 10.0];
        OptionRight[] rights = [OptionRight.Call, OptionRight.Put, OptionRight.Call];
        var market = MarketSlabView.Create(slab, dag, [df], spreadVols: spreadVols, taus: taus, strikes: strikes, optionRights: rights);

        var book0 = MakeId(3001);
        var legs = new FtrLegSpec[]
        {
            // Negative spread: NODE_A(46) - NODE_B(56) = -10, Call K=-5, PJM +1, scale 100
            new(MakeId(3100), book0, 1, 2, 100.0, +1, FtrLegKind.BachelierSpreadOption, 0),
            // NYISO -1 spread: -(NODE_C(37) - NODE_A(46)) = +9, Put K=2, scale 150
            new(MakeId(3101), book0, 4, 1, 150.0, -1, FtrLegKind.BachelierSpreadOption, 1),
            // Positive cross-hub spread: NODE_B(56) - NODE_C(37) = +19, Call K=10, PJM +1, scale 80
            new(MakeId(3102), book0, 2, 4, 80.0, +1, FtrLegKind.BachelierSpreadOption, 2)
        };
        var portfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, legs);
        var run = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, [0, 1, 2, 3, 4], 0.01, DeterministicBinary64.PolicyId);

        // Compute independent closed-form oracle in 30-digit LatticeDecimal.
        var o0 = BachelierClosedFormLatticeOracle(OptionRight.Call, -10.0, -5.0, 12.0, 0.5, df);
        var o1 = BachelierClosedFormLatticeOracle(OptionRight.Put, 9.0, 2.0, 9.5, 0.75, df);
        var o2 = BachelierClosedFormLatticeOracle(OptionRight.Call, 19.0, 10.0, 8.0, 0.25, df);

        double expBase = 100.0 * o0.Price + 150.0 * o1.Price + 80.0 * o2.Price;
        RequireClose(run.BookBasePv[0], expBase, 1e-10, 1e-12, "Bachelier LatticeDecimal Base PV");

        // Analytical deltas & gammas per curve point:
        // Point 1 (NODE_A): leg0 (+1*100), leg1 (src with sign -1 -> +1*150)
        // Point 2 (NODE_B): leg0 (-1*100), leg2 (+1*80)
        // Point 4 (NODE_C): leg1 (sink with sign -1 -> -1*150), leg2 (-1*80)
        // Point 0 (HUB_1): affects NODE_A and NODE_B equally -> leg0 cancels! leg1 (+150), leg2 (+80)
        // Point 3 (HUB_2): affects NODE_C -> same as point 4!
        RequireClose(run.GetDelta(1, 0), 100.0 * o0.DeltaSpread + 150.0 * o1.DeltaSpread, 1e-4, 1e-5, "NODE_A Bachelier Delta");
        RequireClose(run.GetGamma(1, 0), 100.0 * o0.GammaSpread + 150.0 * o1.GammaSpread, 1e-3, 1e-4, "NODE_A Bachelier Gamma");
        RequireClose(run.GetDelta(0, 0), 150.0 * o1.DeltaSpread + 80.0 * o2.DeltaSpread, 1e-4, 1e-5, "HUB_1 Bachelier Delta (leg0 cancelled)");
        RequireClose(run.GetGamma(0, 0), 150.0 * o1.GammaSpread + 80.0 * o2.GammaSpread, 1e-3, 1e-4, "HUB_1 Bachelier Gamma (leg0 cancelled)");
        RequireClose(run.GetDelta(3, 0), -150.0 * o1.DeltaSpread - 80.0 * o2.DeltaSpread, 1e-4, 1e-5, "HUB_2 Bachelier Delta");
    }

    // 4. Cancellation-skipping bit-for-bit identity proof across intra-hub, cross-hub, scaled curves, Bachelier & Kirk.
    private static void CheckCancellationSkippingBitIdentityProof()
    {
        var tenors = MonthlyTenors(2027, 1, 2);
        // 0: HUB_A (Direct)
        // 1: HUB_B (Direct)
        // 2: ZONE_A (Add, parent=0)
        // 3: PNODE_A1 (Add, parent=2)
        // 4: PNODE_A2 (Add, parent=2)
        // 5: PNODE_A_SCALED (MultiplyScale, parent=2, scale=1.05) -> dP = 1.05*h != h! MUST NOT skip vs PNODE_A1!
        // 6: PNODE_B1 (Add, parent=1)
        var topo = CurveTopologyCodec.Build(
        [
            new("HUB_A", -1, CurveDagOpCode.DirectQuote),
            new("HUB_B", -1, CurveDagOpCode.DirectQuote),
            new("ZONE_A", 0, CurveDagOpCode.AddSpread),
            new("PNODE_A1", 2, CurveDagOpCode.AddSpread),
            new("PNODE_A2", 2, CurveDagOpCode.AddSpread),
            new("PNODE_A_SCALED", 2, CurveDagOpCode.MultiplyScale, 1_050_000L),
            new("PNODE_B1", 1, CurveDagOpCode.AddSpread)
        ], tenors);
        var dag = CurveDagSoa.FromTopology(topo);
        var slab = EncodeDoubleSlab(topo,
        [
            50.0, 52.0,  // HUB_A
            45.0, 47.0,  // HUB_B
            2.0,  1.5,   // ZONE_A
            3.5,  2.5,   // PNODE_A1 (55.5, 56.0)
            -1.5, -2.0,  // PNODE_A2 (50.5, 51.5)
            0.5,  0.25,  // PNODE_A_SCALED (55.1, 56.425)
            1.25, -0.5   // PNODE_B1 (46.25, 46.5)
        ]);

        // Option param slots:
        // 0: intra-hub Bachelier Call
        // 1: scaled-curve Bachelier Call (MUST NOT skip)
        // 2: intra-hub Kirk Call (MUST NOT skip - lognormal is not shift-invariant!)
        // 3: cross-hub Bachelier Put
        var market = MarketSlabView.Create(slab, dag, [0.99, 0.98],
            spreadVols: [10.0, 10.0, 0.0, 12.0],
            taus: [0.5, 0.5, 0.5, 0.75],
            strikes: [2.0, 0.0, 1.5, 3.0],
            optionRights: [OptionRight.Call, OptionRight.Call, OptionRight.Call, OptionRight.Put],
            kirkLongVols: [0.0, 0.0, 0.35, 0.0],
            kirkShortVols: [0.0, 0.0, 0.25, 0.0],
            kirkCorrelations: [0.0, 0.0, 0.7, 0.0]);

        var b0 = MakeId(4001);
        var b1 = MakeId(4002);
        var legs = new FtrLegSpec[]
        {
            // Intra-hub/intra-zone linear obligations (MUST skip on HUB_A and ZONE_A shocks!)
            new(MakeId(4100), b0, topo.PointIndex(3, 0), topo.PointIndex(4, 0), 250.0, +1, FtrLegKind.LinearObligation),
            new(MakeId(4101), b1, topo.PointIndex(4, 1), topo.PointIndex(3, 1), 180.0, -1, FtrLegKind.LinearObligation),
            // Cross-hub linear obligation (MUST NOT skip)
            new(MakeId(4102), b0, topo.PointIndex(3, 0), topo.PointIndex(6, 0), 120.0, +1, FtrLegKind.LinearObligation),
            // Scaled intra-hub linear obligation (dSink=1.05*h != dSrc=h -> MUST NOT skip!)
            new(MakeId(4103), b1, topo.PointIndex(5, 0), topo.PointIndex(3, 0), 300.0, +1, FtrLegKind.LinearObligation),
            // Intra-hub Bachelier spread option (netShift == 0 strictly -> skips cleanly with bit-identity!)
            new(MakeId(4104), b0, topo.PointIndex(3, 0), topo.PointIndex(4, 0), 150.0, +1, FtrLegKind.BachelierSpreadOption, 0),
            // Scaled intra-hub Bachelier spread option (dSink=1.05*h != dSrc=h -> MUST NOT skip!)
            new(MakeId(4105), b1, topo.PointIndex(5, 0), topo.PointIndex(4, 0), 100.0, +1, FtrLegKind.BachelierSpreadOption, 1),
            // Intra-hub Kirk spread option (lognormal -> MUST NOT skip!)
            new(MakeId(4106), b0, topo.PointIndex(3, 0), topo.PointIndex(4, 0), 200.0, +1, FtrLegKind.KirkSpreadOption, 2),
            // Cross-hub Bachelier Put
            new(MakeId(4107), b1, topo.PointIndex(3, 1), topo.PointIndex(6, 1), 90.0, -1, FtrLegKind.BachelierSpreadOption, 3)
        };
        var portfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, legs);
        var allPoints = Enumerable.Range(0, topo.PointCount).ToArray();

        var withSkip = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, allPoints, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 2);
        var noSkip = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, allPoints, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: false, maxDegreeOfParallelism: 2);

        // Bit-for-bit identical Base PV, Deltas, Gammas, CSR structure, diagnostics, and warning count!
        RequireBitIdenticalLadders(withSkip, noSkip, "cancellation skipping true vs false", checkWorkCounters: false);
        Require(withSkip.Work.SkippedCancellations == 6,
            $"expected exactly 6 skipped cancellations (2 linear + 1 Bachelier on HUB_A & ZONE_A across tenors 0/1), got {withSkip.Work.SkippedCancellations}");
        Require(noSkip.Work.SkippedCancellations == 0, "disable skipping must have 0 skipped cancellations");
        Require(withSkip.Work.UnitEvals < noSkip.Work.UnitEvals, "skipping must strictly reduce UnitEvals");

        // Isolation proof 1: Kirk-only intra-hub spread MUST NOT skip and MUST have non-zero hub Delta & Gamma!
        var kirkOnly = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [legs[6]]);
        var kirkSkip = FtrSoaEngine.CalculateBlackBoxLadder(market, kirkOnly, [topo.PointIndex(0, 0), topo.PointIndex(2, 0)], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true);
        var kirkNoSkip = FtrSoaEngine.CalculateBlackBoxLadder(market, kirkOnly, [topo.PointIndex(0, 0), topo.PointIndex(2, 0)], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: false);
        Require(kirkSkip.Work.SkippedCancellations == 0, "Kirk spread option must NEVER be skipped on intra-hub shock");
        Require(Math.Abs(kirkSkip.GetDelta(0, 0)) > 1e-4, $"Kirk intra-hub spread must have non-zero hub delta, got {kirkSkip.GetDelta(0, 0):R}");
        RequireBitIdenticalLadders(kirkSkip, kirkNoSkip, "Kirk isolation", checkWorkCounters: true);

        // Isolation proof 2: Scaled-curve intra-hub linear obligation MUST NOT skip and MUST match exact 0.05 * scale * df!
        var scaledOnly = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [legs[3]]);
        var scaledSkip = FtrSoaEngine.CalculateBlackBoxLadder(market, scaledOnly, [topo.PointIndex(0, 0)], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true);
        Require(scaledSkip.Work.SkippedCancellations == 0, "scaled curve spread (netShift = 0.05*h != 0) must NEVER be skipped");
        RequireClose(scaledSkip.GetDelta(0, 0), 0.05 * 300.0 * 0.99, 1e-10, 1e-12, "scaled curve hub delta");

        // Isolation proof 3: Bachelier-only intra-hub spread MUST skip with exact 0.0 delta/gamma and bit-identity!
        var bachOnly = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [legs[4]]);
        var bachSkip = FtrSoaEngine.CalculateBlackBoxLadder(market, bachOnly, [topo.PointIndex(0, 0), topo.PointIndex(2, 0)], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true);
        var bachNoSkip = FtrSoaEngine.CalculateBlackBoxLadder(market, bachOnly, [topo.PointIndex(0, 0), topo.PointIndex(2, 0)], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: false);
        Require(bachSkip.Work.SkippedCancellations == 2, "Bachelier intra-hub spread must skip on both HUB_A and ZONE_A");
        Require(bachSkip.GetDelta(0, 0) == 0.0 && bachSkip.GetGamma(0, 0) == 0.0, "Bachelier intra-hub hub delta/gamma must be exact 0.0");
        RequireBitIdenticalLadders(bachSkip, bachNoSkip, "Bachelier isolation", checkWorkCounters: false);
    }

    // 5. Linear incidence accelerator equivalence proof across hubs, zones, pnodes & mixed linear/Bachelier/Kirk + FD cancellation diagnostics.
    private static void CheckLinearAcceleratorEquivalenceAndCancellationDiagnostics()
    {
        var (market, portfolio, topo) = BuildMixedTestFixture();
        var allPoints = Enumerable.Range(0, topo.PointCount).ToArray();

        var report = FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(
            market, portfolio, allPoints, 0.05, DeterministicBinary64.PolicyId,
            deltaAbsTol: 1e-7, deltaRelTol: 1e-8, gammaAbsTol: 1e-5, gammaRelTol: 1e-6,
            enableCancellationSkipping: true, maxDegreeOfParallelism: 2, throwOnMismatch: true);
        Require(report.Passed, $"VerifyAcceleratorAgainstBlackBox failed: {report.FailureDetail}");
        Require(report.FactorsCompared == topo.PointCount, "factors compared mismatch");
        Require(report.BookFactorPairsCompared == topo.PointCount * portfolio.BookCount, "pairs compared mismatch");
        Require(report.MaxBasePvDiff == 0.0, "Base PV must match bit-for-bit between accelerator and black-box");

        // CalculateFullLinearAcceleratedLadder must match CalculateLinearAcceleratedLadder(allPoints) bit-for-bit.
        var fullAccel = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, portfolio, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 2);
        var explicitAccel = FtrSoaEngine.CalculateLinearAcceleratedLadder(market, portfolio, allPoints, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 2);
        RequireBitIdenticalLadders(fullAccel, explicitAccel, "FullAccel vs ExplicitAccel", checkWorkCounters: true);

        // Dense materialization parity check.
        var denseD = fullAccel.ToDenseDeltas();
        var denseG = fullAccel.ToDenseGammas();
        Require(denseD.Length == topo.PointCount * portfolio.BookCount, "dense deltas length mismatch");
        for (int f = 0; f < topo.PointCount; f++)
        {
            for (int b = 0; b < portfolio.BookCount; b++)
            {
                Require(BitConverter.DoubleToInt64Bits(denseD[f * portfolio.BookCount + b]) == BitConverter.DoubleToInt64Bits(fullAccel.GetDelta(f, b)), "dense delta mismatch");
                Require(BitConverter.DoubleToInt64Bits(denseG[f * portfolio.BookCount + b]) == BitConverter.DoubleToInt64Bits(fullAccel.GetGamma(f, b)), "dense gamma mismatch");
            }
        }

        // Healthy bump 0.05 -> 0 cancellation warnings; tiny bump 1e-12 -> cancellation warning surfaced!
        var healthyBb = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, [0, 1], 0.05, DeterministicBinary64.PolicyId, captureDiagnostics: true);
        Require(healthyBb.CancellationWarningCount == 0, $"healthy 0.05 bump should have 0 warnings, got {healthyBb.CancellationWarningCount}");
        var tinyBb = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, [0, 1], 1e-12, DeterministicBinary64.PolicyId, captureDiagnostics: true);
        Require(tinyBb.CancellationWarningCount > 0, "tiny 1e-12 bump must surface CancellationWarningCount > 0");
        Require(tinyBb.Diagnostics.Any(d => d.Diagnostic.CancellationWarning && !string.IsNullOrWhiteSpace(d.Diagnostic.WarningReason)),
            "tiny 1e-12 bump must attach warning reason on captured diagnostics");
    }

    // 6. Strict bit-for-bit determinism across 1T/2T/4T/8T AND across 5 random leg permutations, plus deterministic parallel exceptions.
    private static void CheckStrictDeterminismAcrossThreadsAndPermutations()
    {
        var (market, portfolio, topo, rawLegs) = BuildMixedTestFixtureWithLegs();
        var allPoints = Enumerable.Range(0, topo.PointCount).ToArray();

        var base1 = FtrSoaEngine.EvaluateBase(market, portfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 1);
        var bb1 = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, allPoints, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 1);
        var ac1 = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, portfolio, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 1);

        foreach (int threads in new[] { 2, 4, 8 })
        {
            var baseT = FtrSoaEngine.EvaluateBase(market, portfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: threads);
            Require(baseT.Work == base1.Work, $"Base work drift at {threads}T");
            for (int b = 0; b < base1.BookBasePv.Length; b++)
                Require(BitConverter.DoubleToInt64Bits(baseT.BookBasePv[b]) == BitConverter.DoubleToInt64Bits(base1.BookBasePv[b]), $"Base PV bit drift at {threads}T book {b}");

            var bbT = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, allPoints, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: threads);
            RequireBitIdenticalLadders(bb1, bbT, $"BlackBox 1T vs {threads}T", checkWorkCounters: true);

            var acT = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, portfolio, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: threads);
            RequireBitIdenticalLadders(ac1, acT, $"Accel 1T vs {threads}T", checkWorkCounters: true);
        }

        // 5 random permutations of input leg ordering -> bit-for-bit identical under 4 threads!
        var rng = new Random(20261207);
        for (int perm = 0; perm < 5; perm++)
        {
            var shuffled = rawLegs.OrderBy(_ => rng.Next()).ToArray();
            var permPortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, shuffled);

            var baseP = FtrSoaEngine.EvaluateBase(market, permPortfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 4);
            for (int b = 0; b < base1.BookBasePv.Length; b++)
                Require(BitConverter.DoubleToInt64Bits(baseP.BookBasePv[b]) == BitConverter.DoubleToInt64Bits(base1.BookBasePv[b]), $"Perm {perm} Base PV bit drift");

            var bbP = FtrSoaEngine.CalculateBlackBoxLadder(market, permPortfolio, allPoints, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 4);
            RequireBitIdenticalLadders(bb1, bbP, $"BlackBox perm {perm}", checkWorkCounters: true);

            var acP = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, permPortfolio, 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 4);
            RequireBitIdenticalLadders(ac1, acP, $"Accel perm {perm}", checkWorkCounters: true);
        }

        // Deterministic parallel exception propagation (massive bump drives Kirk long/short negative -> MarketDataException without AggregateException!).
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, allPoints, 1000.0, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 4),
            "spread_option_inputs",
            "parallel Kirk negative price refusal without AggregateException");

        // Pre-cancelled CancellationToken raises OperationCanceledException immediately.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool canceled = false;
        try { FtrSoaEngine.EvaluateBase(market, portfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2, cancellation: cts.Token); }
        catch (OperationCanceledException) { canceled = true; }
        Require(canceled, "EvaluateBase must honor CancellationToken");
    }

    // 7. Adversarial edge cases & fast-path parity: zero-scale legs, empty portfolios/shocks, pure-linear & pure-option
    //    fast paths, exact linear+option delta cancellation in CSR merge, option-input refusals, low-level topology
    //    corruption & negative MultiplyScale, multi-fault lowest-index parallel determinism, fast-FD parity, and verifier failure reporting.
    private static void CheckAdversarialEdgeCasesAndFastPathParity()
    {
        var tenors = MonthlyTenors(2027, 1, 2);
        var topo = CurveTopologyCodec.Build(
        [
            new("HUB_0", -1, CurveDagOpCode.DirectQuote),
            new("NEG_SCALED", 0, CurveDagOpCode.MultiplyScale, -1_050_000L), // -1.05 * HUB_0 + spread
            new("CHILD_A", 1, CurveDagOpCode.AddSpread),
            new("HUB_1", -1, CurveDagOpCode.DirectQuote)
        ], tenors);
        var dag = CurveDagSoa.FromTopology(topo);
        var slab = EncodeDoubleSlab(topo,
        [
            40.0, 42.0,  // HUB_0
            100.0, 105.0, // NEG_SCALED -> 58.0, 60.9
            2.0, -1.0,    // CHILD_A -> 60.0, 59.9
            50.0, 51.0    // HUB_1
        ]);
        var market = MarketSlabView.Create(slab, dag, [0.99, 0.98],
            spreadVols: [0.0, 8.0],
            taus: [0.5, 0.5],
            strikes: [-5.0, 1.0],
            optionRights: [OptionRight.Call, OptionRight.Call],
            kirkLongVols: [0.0, 0.30],
            kirkShortVols: [0.0, 0.25],
            kirkCorrelations: [0.0, 0.5]);

        // (a) Negative MultiplyScale forward evaluation, shock propagation, and accelerator parity!
        RequireClose(market.GetPrice(topo.PointIndex(1, 0)), 58.0, 1e-12, 1e-12, "negative MultiplyScale t0");
        RequireClose(market.GetPrice(topo.PointIndex(2, 0)), 60.0, 1e-12, 1e-12, "child of negative MultiplyScale t0");
        var b0 = MakeId(8101);
        var negScaleLegs = new FtrLegSpec[]
        {
            new(MakeId(8201), b0, topo.PointIndex(2, 0), topo.PointIndex(3, 0), 200.0, +1, FtrLegKind.LinearObligation),
            new(MakeId(8202), b0, topo.PointIndex(2, 0), topo.PointIndex(3, 0), 100.0, +1, FtrLegKind.BachelierSpreadOption, 1)
        };
        var negScalePortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, negScaleLegs);
        var negReport = FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(
            market, negScalePortfolio, Enumerable.Range(0, topo.PointCount).ToArray(), 0.05, DeterministicBinary64.PolicyId,
            deltaAbsTol: 1e-7, deltaRelTol: 1e-8, gammaAbsTol: 1e-5, gammaRelTol: 1e-6, maxDegreeOfParallelism: 2);
        Require(negReport.Passed, $"negative MultiplyScale accelerator mismatch: {negReport.FailureDetail}");

        // (b) Zero-scale leg on non-zero book must NOT raise false CancellationWarning and must match accelerator.
        var zeroScalePortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount,
        [
            new FtrLegSpec(MakeId(8210), b0, topo.PointIndex(0, 0), -1, 100.0, +1, FtrLegKind.LinearObligation),
            new FtrLegSpec(MakeId(8211), b0, topo.PointIndex(3, 1), -1, 0.0, +1, FtrLegKind.LinearObligation)
        ]);
        var zsBb = FtrSoaEngine.CalculateBlackBoxLadder(market, zeroScalePortfolio, [topo.PointIndex(3, 1)], 0.05, DeterministicBinary64.PolicyId, captureDiagnostics: true);
        var zsBbFast = FtrSoaEngine.CalculateBlackBoxLadder(market, zeroScalePortfolio, [topo.PointIndex(3, 1)], 0.05, DeterministicBinary64.PolicyId, captureDiagnostics: false);
        Require(zsBb.CancellationWarningCount == 0, "zero-scale leg must not raise false cancellation warning");
        Require(zsBb.NonZeroEntryCount == 0, "zero-scale leg must have 0 sensitivity entries");
        RequireBitIdenticalLadders(zsBb, zsBbFast, "zero-scale captureDiagnostics true vs false", checkWorkCounters: true);

        // (c) Pure linear portfolio exercises the zero-merge fast path and matches black-box.
        var pureLinear = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount,
        [
            new FtrLegSpec(MakeId(8220), b0, topo.PointIndex(2, 0), topo.PointIndex(0, 0), 150.0, +1, FtrLegKind.LinearObligation),
            new FtrLegSpec(MakeId(8221), MakeId(8102), topo.PointIndex(3, 1), topo.PointIndex(0, 1), 80.0, -1, FtrLegKind.LinearObligation)
        ]);
        var pureLinFull = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, pureLinear, 0.05, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2);
        Require(pureLinFull.Work.UnitEvals == pureLinear.LegCount, "pure linear accelerator must perform 0 shock unit evals beyond base");
        Require(FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(
            market, pureLinear, Enumerable.Range(0, topo.PointCount).ToArray(), 0.05, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2).Passed,
            "pure linear accelerator must match black-box");

        // (d) Pure option portfolio exercises LinearLegCount == 0 in accelerator and is bit-for-bit identical to black-box.
        var pureOpt = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount,
        [
            new FtrLegSpec(MakeId(8230), b0, topo.PointIndex(2, 0), topo.PointIndex(3, 0), 50.0, +1, FtrLegKind.BachelierSpreadOption, 1),
            new FtrLegSpec(MakeId(8231), b0, topo.PointIndex(2, 0), topo.PointIndex(3, 0), 40.0, +1, FtrLegKind.KirkSpreadOption, 1)
        ]);
        var optAllPts = Enumerable.Range(0, topo.PointCount).ToArray();
        var pureOptBb = FtrSoaEngine.CalculateBlackBoxLadder(market, pureOpt, optAllPts, 0.05, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2, captureDiagnostics: false);
        var pureOptAc = FtrSoaEngine.CalculateLinearAcceleratedLadder(market, pureOpt, optAllPts, 0.05, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2, captureDiagnostics: false);
        RequireBitIdenticalLadders(pureOptBb, pureOptAc, "pure option black-box vs accelerated", checkWorkCounters: false);

        // (e) Exact linear + option delta cancellation on the same (factor, book) pair -> CSR omits exact (0, 0) cleanly!
        // Slot 0 has spreadVol=0, strike=-5, Call on spread (60 - 50 = +10) -> deep ITM intrinsic (10 - (-5))*0.99 = +14.85,
        // exact delta wrt HUB_1 (src) = -100 * 0.99 = -99, gamma = 0. Pair with linear leg +100 on HUB_1 (+99 delta)!
        var cancelPortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount,
        [
            new FtrLegSpec(MakeId(8240), b0, topo.PointIndex(2, 0), topo.PointIndex(3, 0), 100.0, +1, FtrLegKind.BachelierSpreadOption, 0),
            new FtrLegSpec(MakeId(8241), b0, topo.PointIndex(3, 0), -1, 100.0, +1, FtrLegKind.LinearObligation)
        ]);
        var cancelAc = FtrSoaEngine.CalculateLinearAcceleratedLadder(market, cancelPortfolio, [topo.PointIndex(3, 0)], 0.05, DeterministicBinary64.PolicyId);
        RequireClose(cancelAc.GetDelta(0, 0), 0.0, 1e-11, 1e-12, "linear+option exact cancellation delta");
        Require(cancelAc.GetGamma(0, 0) == 0.0, "linear+option exact cancellation gamma");
        Require(FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(
            market, cancelPortfolio, [topo.PointIndex(3, 0)], 0.05, DeterministicBinary64.PolicyId).Passed,
            "linear+option cancellation matches black-box");

        // (f) Empty portfolio & empty shockedPoints validation checks.
        var emptyPortfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, []);
        var emptyBase = FtrSoaEngine.EvaluateBase(market, emptyPortfolio, DeterministicBinary64.PolicyId);
        Require(emptyBase.BookIds.IsEmpty && emptyBase.BookBasePv.IsEmpty && emptyBase.Work == default, "empty portfolio base mismatch");
        var emptyShocks = FtrSoaEngine.CalculateLinearAcceleratedLadder(market, pureLinear, [], 0.05, DeterministicBinary64.PolicyId);
        Require(emptyShocks.ShockedPoints.IsEmpty && emptyShocks.NonZeroEntryCount == 0 && emptyShocks.BookBasePv.Length == 2, "empty shocks mismatch");

        // Partial slab to test empty portfolio rejecting absent shocked point + fast byte-mask scan on full ladder (both full byte and tail bit).
        var partialVals = new double?[topo.PointCount];
        for (int i = 0; i < partialVals.Length; i++) partialVals[i] = 10.0;
        partialVals[topo.PointIndex(3, 1)] = null; // last point (bit 7 of byte 0)
        var partialSlab = EncodeDoubleSlab(topo, partialVals);
        var partialMarket = MarketSlabView.Create(partialSlab, dag, [0.99, 0.98]);
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(partialMarket, emptyPortfolio, [topo.PointIndex(3, 1)], 0.05, DeterministicBinary64.PolicyId),
            "missing_grid_mark",
            "empty portfolio still validates shockedPoints");
        ExpectMarketError(
            () => FtrSoaEngine.CalculateFullLinearAcceleratedLadder(partialMarket, emptyPortfolio, 0.05, DeterministicBinary64.PolicyId),
            "missing_grid_mark",
            "full accelerated ladder fast mask check refuses absent point");

        // Tail-bit fast mask check on non-multiple-of-8 point count (3 nodes x 3 tenors = 9 points -> 1 full byte + 1 tail bit).
        var nineTopo = CurveTopologyCodec.Build([new("N0", -1, CurveDagOpCode.DirectQuote), new("N1", -1, CurveDagOpCode.DirectQuote), new("N2", -1, CurveDagOpCode.DirectQuote)], MonthlyTenors(2027, 1, 3));
        var nineDag = CurveDagSoa.FromTopology(nineTopo);
        var nineVals = Enumerable.Repeat<double?>(25.0, 9).ToArray();
        nineVals[8] = null; // tail bit 0 of byte 1!
        var nineMarket = MarketSlabView.Create(EncodeDoubleSlab(nineTopo, nineVals), nineDag, [0.99, 0.98, 0.97]);
        var nineEmpty = PortfolioSoa.Build(3, 3, []);
        ExpectMarketError(
            () => FtrSoaEngine.CalculateFullLinearAcceleratedLadder(nineMarket, nineEmpty, 0.05, DeterministicBinary64.PolicyId),
            "missing_grid_mark",
            "full accelerated ladder tail-bit mask check refuses absent point 8");

        // (g) Option parameter validation refusals on MarketSlabView.Create & EvaluateBase.
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, 0.98], spreadVols: [5.0]), "option_inputs", "spreadVols without strikes/taus/rights");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, 0.98], taus: [0.5], strikes: [1.0], optionRights: [OptionRight.Call]), "option_inputs", "strikes/taus/rights without any vol array");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, 0.98], taus: [0.5], strikes: [1.0], optionRights: [OptionRight.Call], kirkLongVols: [0.2]), "spread_option_inputs", "partial Kirk arrays");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, 0.98], spreadVols: [-1.0], taus: [0.5], strikes: [1.0], optionRights: [OptionRight.Call]), "option_inputs", "negative spreadVol");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, 0.98], spreadVols: [5.0], taus: [-0.1], strikes: [1.0], optionRights: [OptionRight.Call]), "option_inputs", "negative tau");
        ExpectMarketError(() => MarketSlabView.Create(slab, dag, [0.99, 0.98], taus: [0.5], strikes: [1.0], optionRights: [OptionRight.Call], kirkLongVols: [0.2], kirkShortVols: [0.2], kirkCorrelations: [1.5]), "spread_option_inputs", "Kirk corr > 1");

        var linearOnlyMarket = MarketSlabView.Create(slab, dag, [0.99, 0.98]);
        ExpectMarketError(() => FtrSoaEngine.EvaluateBase(linearOnlyMarket, pureOpt, DeterministicBinary64.PolicyId), "option_inputs", "option leg on linear-only MarketSlabView");
        var kirkPutMarket = MarketSlabView.Create(slab, dag, [0.99, 0.98], taus: [0.5], strikes: [1.0], optionRights: [OptionRight.Put], kirkLongVols: [0.2], kirkShortVols: [0.2], kirkCorrelations: [0.5]);
        var kirkPutPort = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, [new FtrLegSpec(MakeId(8250), b0, topo.PointIndex(2, 0), topo.PointIndex(3, 0), 10.0, +1, FtrLegKind.KirkSpreadOption, 0)]);
        ExpectMarketError(() => FtrSoaEngine.EvaluateBase(kirkPutMarket, kirkPutPort, DeterministicBinary64.PolicyId), "unsupported_option_right", "Kirk Put refused");

        // (h) Low-level CurveTopologyCodec binary corruption checks (reserved != 0, invalid hasScale/opcode/UTF-8, NUL char).
        ExpectMarketError(() => CurveTopologyCodec.Encode([new("A\0B", -1, CurveDagOpCode.DirectQuote)], tenors), "curve_topology_node", "NUL char in node code");
        var singlePayload = CurveTopologyCodec.Encode([new("AB", -1, CurveDagOpCode.DirectQuote)], MonthlyTenors(2027, 1, 1));
        // Layout: 24 (hdr) + 8 (1 tenor) + 2 (codeLen=2) + 2 ("AB") + 4 (parent) + 1 (op) + 1 (hasScale) + 2 (reserved) + 8 (scale)
        int nodeBase = 24 + 8;
        var badUtf8 = (byte[])singlePayload.Clone();
        badUtf8[nodeBase + 2] = 0xFF;
        ExpectMarketError(() => CurveTopologyCodec.Decode(badUtf8), "curve_topology_node", "invalid UTF-8 node code");
        var badOp = (byte[])singlePayload.Clone();
        badOp[nodeBase + 2 + 2 + 4] = 99;
        ExpectMarketError(() => CurveTopologyCodec.Decode(badOp), "curve_topology_opcode", "invalid opcode byte");
        var badHasScale = (byte[])singlePayload.Clone();
        badHasScale[nodeBase + 2 + 2 + 4 + 1] = 2;
        ExpectMarketError(() => CurveTopologyCodec.Decode(badHasScale), "curve_topology_scale", "invalid hasScale byte");
        var badReserved = (byte[])singlePayload.Clone();
        badReserved[nodeBase + 2 + 2 + 4 + 2] = 1;
        ExpectMarketError(() => CurveTopologyCodec.Decode(badReserved), "curve_topology_header", "non-zero reserved bytes");
        var badZeroScale = (byte[])singlePayload.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(badZeroScale.AsSpan(nodeBase + 2 + 2 + 4 + 4, 8), 123L);
        ExpectMarketError(() => CurveTopologyCodec.Decode(badZeroScale), "curve_topology_scale", "non-zero scale when hasScale == 0");

        // (i) Large > 2^53 scaled value boundary conversion through ExactDecimal fallback.
        const long bigScaled = 10_000_000_000_000_000L; // 10^16 > 2^53 (~9.007e15), equals 10^10 currency/MWh
        var bigTopo = CurveTopologyCodec.Build([new("BIG_HUB", -1, CurveDagOpCode.DirectQuote)], MonthlyTenors(2027, 1, 1));
        var bigDag = CurveDagSoa.FromTopology(bigTopo);
        var bigSlabBytes = CurveGridSlabCodec.Encode(1, 1, bigTopo.LayoutSha256.AsSpan(), [0x01], [bigScaled]);
        var bigSlab = CurveGridSlabCodec.Decode(bigSlabBytes, 1, 1, bigTopo.LayoutSha256.AsSpan());
        var bigMarket = MarketSlabView.Create(bigSlab, bigDag, [1.0]);
        Require(bigMarket.GetPrice(0) == 10_000_000_000.0, "large > 2^53 scaled int64 boundary conversion mismatch");

        // (j) Multi-fault lowest-index deterministic exception ordering across 1T, 2T, 4T, 8T in chunked EvaluateBase!
        var mfTopo = CurveTopologyCodec.Build(
        [
            new("VALID_NODE", -1, CurveDagOpCode.DirectQuote),
            new("ABSENT_FIRST", -1, CurveDagOpCode.DirectQuote),
            new("ABSENT_SECOND", -1, CurveDagOpCode.DirectQuote)
        ], MonthlyTenors(2027, 1, 1));
        var mfDag = CurveDagSoa.FromTopology(mfTopo);
        var mfMarket = MarketSlabView.Create(EncodeDoubleSlab(mfTopo, [50.0, null, null]), mfDag, [1.0]);
        var mfLegs = new FtrLegSpec[3000];
        for (int i = 0; i < mfLegs.Length; i++)
        {
            int pt = i == 50 ? 1 : (i == 2200 ? 2 : 0);
            mfLegs[i] = new FtrLegSpec(MakeId(20_000 + i), b0, pt, -1, 10.0, +1, FtrLegKind.LinearObligation);
        }
        var mfPortfolio = PortfolioSoa.Build(3, 1, mfLegs);
        foreach (int threads in new[] { 1, 2, 4, 8 })
        {
            MarketDataException? caught = null;
            try { FtrSoaEngine.EvaluateBase(mfMarket, mfPortfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: threads); }
            catch (MarketDataException ex) { caught = ex; }
            Require(caught is not null && caught.Code == "missing_grid_mark" && caught.Message.Contains("ABSENT_FIRST", StringComparison.Ordinal),
                $"EvaluateBase {threads}T must deterministically throw lowest-index failure ABSENT_FIRST, got: {caught?.Message}");
        }

        // (k) Fast finite-difference path (captureDiagnostics: false) matches captureDiagnostics: true bit-for-bit across healthy, borderline, and cancellation bumps!
        var (mixMarket, mixPort, mixTopo) = BuildMixedTestFixture();
        var mixPts = Enumerable.Range(0, mixTopo.PointCount).ToArray();
        foreach (double h in new[] { 0.05, 1e-6, 1e-12 })
        {
            var diagTrue = FtrSoaEngine.CalculateBlackBoxLadder(mixMarket, mixPort, mixPts, h, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2, captureDiagnostics: true);
            var diagFalse = FtrSoaEngine.CalculateBlackBoxLadder(mixMarket, mixPort, mixPts, h, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 2, captureDiagnostics: false);
            RequireBitIdenticalLadders(diagTrue, diagFalse, $"captureDiagnostics parity h={h:E1}", checkWorkCounters: true);
        }

        // (l) VerifyAcceleratorAgainstBlackBox mismatch reporting (throwOnMismatch: false vs true).
        var mismatchReport = FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(
            mixMarket, mixPort, [0, 1, 6], 0.05, DeterministicBinary64.PolicyId,
            deltaAbsTol: 0.0, deltaRelTol: 0.0, gammaAbsTol: 0.0, gammaRelTol: 0.0,
            maxDegreeOfParallelism: 2, throwOnMismatch: false);
        Require(!mismatchReport.Passed && !string.IsNullOrWhiteSpace(mismatchReport.FailureDetail), "zero tolerance mismatch must report Passed=false with FailureDetail");
        ExpectMarketError(
            () => FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(
                mixMarket, mixPort, [0, 1, 6], 0.05, DeterministicBinary64.PolicyId,
                deltaAbsTol: 0.0, deltaRelTol: 0.0, gammaAbsTol: 0.0, gammaRelTol: 0.0,
                maxDegreeOfParallelism: 2, throwOnMismatch: true),
            "accelerator_verification_failed",
            "VerifyAcceleratorAgainstBlackBox throwOnMismatch=true");
    }

    // 8. Targeted hardening regressions for codec DoS bounds, MultiplyScale underflow/overflow,
    //    option-only diagnostic scope, widened verification counts, UTF-16 surrogates, extreme bumps,
    //    Kirk NYISO -1 sign, Bachelier outright, and tau == 0 boundaries.
    private static void CheckAdversarialReviewHardeningRegressions()
    {
        var tenors1 = MonthlyTenors(2027, 1, 1);
        var book0 = MakeId(9101);

        // (1) Binary codec memory-amplification DoS guard: 32-byte payload claiming 200,000 nodes x 1 tenor
        //     must refuse with curve_topology_length BEFORE allocating node arrays or dictionaries.
        var dosPayload = new byte[32];
        "OETRMT01"u8.CopyTo(dosPayload.AsSpan(0, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(dosPayload.AsSpan(8, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dosPayload.AsSpan(12, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(dosPayload.AsSpan(16, 4), 200_000u);
        BinaryPrimitives.WriteUInt32LittleEndian(dosPayload.AsSpan(20, 4), 1u);
        BinaryPrimitives.WriteInt32LittleEndian(dosPayload.AsSpan(24, 4), tenors1[0].StartDate.DayNumber);
        BinaryPrimitives.WriteInt32LittleEndian(dosPayload.AsSpan(28, 4), tenors1[0].EndDate.DayNumber);
        long allocBeforeDos = GC.GetAllocatedBytesForCurrentThread();
        ExpectMarketError(() => CurveTopologyCodec.Decode(dosPayload), "curve_topology_length", "200k-node spoofed 32-byte DoS payload");
        long allocAfterDos = GC.GetAllocatedBytesForCurrentThread();
        Require(allocAfterDos - allocBeforeDos < 65_536L,
            $"Spoofed 32-byte topology payload allocated {allocAfterDos - allocBeforeDos} bytes (expected < 64 KiB before node allocation).");

        // (2) Lone UTF-16 surrogate in Encode raises structured MarketDataException("curve_topology_node", ...).
        ExpectMarketError(
            () => CurveTopologyCodec.Encode([new("\uD800", -1, CurveDagOpCode.DirectQuote)], tenors1),
            "curve_topology_node",
            "lone UTF-16 high surrogate in node code");
        ExpectMarketError(
            () => CurveTopologyCodec.Encode([new("NODE_\uDC00", -1, CurveDagOpCode.DirectQuote)], tenors1),
            "curve_topology_node",
            "lone UTF-16 low surrogate in node code");

        // (3) Chained tiny MultiplyScale underflowing dSink to 0.0 on a cross-hub spread MUST NOT be
        //     misclassified as SkippedCancellation and MUST surface CancellationWarning consistently with outright legs.
        const int underflowDepth = 56; // 0.05 * (1e-6)^56 = 5e-338 -> 0.0 in IEEE-754 binary64
        var ufNodes = new CurveTopologyNode[underflowDepth + 2];
        ufNodes[0] = new("UF_HUB", -1, CurveDagOpCode.DirectQuote);
        for (int k = 1; k <= underflowDepth; k++)
            ufNodes[k] = new($"UF_C{k}", k - 1, CurveDagOpCode.MultiplyScale, 1L); // scale = 1e-6
        ufNodes[underflowDepth + 1] = new("UF_OTHER_HUB", -1, CurveDagOpCode.DirectQuote);
        var ufTopo = CurveTopologyCodec.Build(ufNodes, tenors1);
        var ufDag = CurveDagSoa.FromTopology(ufTopo);
        var ufVals = new double?[ufTopo.PointCount];
        ufVals[0] = 50.0;
        for (int k = 1; k < underflowDepth; k++) ufVals[k] = 0.0;
        ufVals[underflowDepth] = 10.0;      // leaf has non-zero evaluated price 10.0
        ufVals[underflowDepth + 1] = 40.0;  // other hub evaluated price 40.0
        var ufMarket = MarketSlabView.Create(EncodeDoubleSlab(ufTopo, ufVals), ufDag, [1.0]);

        var ufScratch = new CurveDagShockScratch();
        var ufAffected = ufDag.CollectAffectedPoints(0, 0.05, ufScratch);
        Require(ufAffected[^1].PointIndex == underflowDepth && ufAffected[^1].Delta == 0.0,
            "expected underflow chain leaf delta to underflow to exact 0.0");

        var ufSpreadPort = PortfolioSoa.Build(ufTopo.NodeCount, 1,
        [
            new FtrLegSpec(MakeId(9201), book0, underflowDepth, underflowDepth + 1, 100.0, +1, FtrLegKind.LinearObligation)
        ]);
        var ufOutrightPort = PortfolioSoa.Build(ufTopo.NodeCount, 1,
        [
            new FtrLegSpec(MakeId(9202), book0, underflowDepth, -1, 100.0, +1, FtrLegKind.LinearObligation)
        ]);

        var ufSpreadSkip = FtrSoaEngine.CalculateBlackBoxLadder(ufMarket, ufSpreadPort, [0], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, captureDiagnostics: true);
        var ufSpreadNoSkip = FtrSoaEngine.CalculateBlackBoxLadder(ufMarket, ufSpreadPort, [0], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: false, captureDiagnostics: true);
        var ufOutright = FtrSoaEngine.CalculateBlackBoxLadder(ufMarket, ufOutrightPort, [0], 0.05, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, captureDiagnostics: true);

        Require(ufSpreadSkip.Work.SkippedCancellations == 0,
            $"underflowed cross-hub spread must NEVER increment SkippedCancellations, got {ufSpreadSkip.Work.SkippedCancellations}");
        Require(ufSpreadSkip.CancellationWarningCount == 1,
            $"underflowed cross-hub spread must surface CancellationWarningCount == 1, got {ufSpreadSkip.CancellationWarningCount}");
        Require(ufOutright.CancellationWarningCount == 1,
            $"underflowed outright leg must surface CancellationWarningCount == 1, got {ufOutright.CancellationWarningCount}");
        RequireBitIdenticalLadders(ufSpreadSkip, ufSpreadNoSkip, "underflowed spread skip=true vs skip=false", checkWorkCounters: true);

        // (4) Shocked endpoint double overflow near double.MaxValue MUST raise numeric_overflow on BOTH
        //     cancelling (skip=true & skip=false) and non-cancelling spread legs (linear and Bachelier).
        const int overflowHops = 50; // 1.5 * (10^6)^50 = 1.5e300, then * 10^8 = 1.5e308 < double.MaxValue (~1.797e308)
        var ovNodes = new CurveTopologyNode[overflowHops + 5];
        ovNodes[0] = new("OV_HUB", -1, CurveDagOpCode.DirectQuote);
        for (int k = 1; k <= overflowHops; k++)
            ovNodes[k] = new($"OV_S{k}", k - 1, CurveDagOpCode.MultiplyScale, 1_000_000_000_000L); // 1e6
        int ovTop = overflowHops + 1;
        int ovChildA = overflowHops + 2;
        int ovChildB = overflowHops + 3;
        int ovOther = overflowHops + 4;
        ovNodes[ovTop] = new("OV_TOP", overflowHops, CurveDagOpCode.MultiplyScale, 100_000_000_000_000L); // 1e8 -> 1.5e308
        ovNodes[ovChildA] = new("OV_CHILD_A", ovTop, CurveDagOpCode.AddSpread);
        ovNodes[ovChildB] = new("OV_CHILD_B", ovTop, CurveDagOpCode.AddSpread);
        ovNodes[ovOther] = new("OV_OTHER", -1, CurveDagOpCode.DirectQuote);
        var ovTopo = CurveTopologyCodec.Build(ovNodes, tenors1);
        var ovDag = CurveDagSoa.FromTopology(ovTopo);
        var ovVals = new double?[ovTopo.PointCount];
        ovVals[0] = 1.5;
        for (int k = 1; k <= ovChildB; k++) ovVals[k] = 0.0;
        ovVals[ovOther] = 10.0;
        var ovMarket = MarketSlabView.Create(EncodeDoubleSlab(ovTopo, ovVals), ovDag, [1.0],
            spreadVols: [10.0], taus: [0.5], strikes: [0.0], optionRights: [OptionRight.Call]);
        RequireClose(ovMarket.GetPrice(ovChildA), 1.5e308, 1e295, 1e-12, "OV_CHILD_A base price near double.MaxValue");

        // Bump 0.5 propagates d = 0.5 * 1e308 = 5e307 (finite), so p + d = 2.0e308 -> +Infinity!
        var ovCancelLinPort = PortfolioSoa.Build(ovTopo.NodeCount, 1,
            [new FtrLegSpec(MakeId(9210), book0, ovChildA, ovChildB, 1.0, +1, FtrLegKind.LinearObligation)]);
        var ovCancelBachPort = PortfolioSoa.Build(ovTopo.NodeCount, 1,
            [new FtrLegSpec(MakeId(9211), book0, ovChildA, ovChildB, 1.0, +1, FtrLegKind.BachelierSpreadOption, 0)]);
        var ovCrossLinPort = PortfolioSoa.Build(ovTopo.NodeCount, 1,
            [new FtrLegSpec(MakeId(9212), book0, ovChildA, ovOther, 1e-305, +1, FtrLegKind.LinearObligation)]);
        var ovCrossBachPort = PortfolioSoa.Build(ovTopo.NodeCount, 1,
            [new FtrLegSpec(MakeId(9213), book0, ovChildA, ovOther, 1e-305, +1, FtrLegKind.BachelierSpreadOption, 0)]);

        foreach (bool skip in new[] { true, false })
        {
            ExpectMarketError(
                () => FtrSoaEngine.CalculateBlackBoxLadder(ovMarket, ovCancelLinPort, [0], 0.5, DeterministicBinary64.PolicyId, enableCancellationSkipping: skip),
                "numeric_overflow", $"cancelling linear spread endpoint overflow (skip={skip})");
            ExpectMarketError(
                () => FtrSoaEngine.CalculateBlackBoxLadder(ovMarket, ovCancelBachPort, [0], 0.5, DeterministicBinary64.PolicyId, enableCancellationSkipping: skip),
                "numeric_overflow", $"cancelling Bachelier spread endpoint overflow (skip={skip})");
        }
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(ovMarket, ovCrossLinPort, [0], 0.5, DeterministicBinary64.PolicyId),
            "numeric_overflow", "non-cancelling linear spread endpoint overflow");
        ExpectMarketError(
            () => FtrSoaEngine.CalculateBlackBoxLadder(ovMarket, ovCrossBachPort, [0], 0.5, DeterministicBinary64.PolicyId),
            "numeric_overflow", "non-cancelling Bachelier spread endpoint overflow");

        // (5) Option-only diagnostic scope flag (IsOptionOnlySubBook) on mixed linear + option book.
        var scopeTopo = CurveTopologyCodec.Build(
        [
            new("HUB_S0", -1, CurveDagOpCode.DirectQuote),
            new("HUB_S1", -1, CurveDagOpCode.DirectQuote)
        ], tenors1);
        var scopeDag = CurveDagSoa.FromTopology(scopeTopo);
        var scopeSlab = EncodeDoubleSlab(scopeTopo, [55.0, 48.0]);
        var scopeMarket = MarketSlabView.Create(scopeSlab, scopeDag, [0.98],
            spreadVols: [10.0], taus: [0.5], strikes: [2.0], optionRights: [OptionRight.Call]);
        var linLeg = new FtrLegSpec(MakeId(9220), book0, 0, 1, 500.0, +1, FtrLegKind.LinearObligation);
        var optLeg = new FtrLegSpec(MakeId(9221), book0, 0, 1, 100.0, +1, FtrLegKind.BachelierSpreadOption, 0);
        var mixedScopePort = PortfolioSoa.Build(2, 1, [linLeg, optLeg]);
        var optOnlyScopePort = PortfolioSoa.Build(2, 1, [optLeg]);

        var scopeBb = FtrSoaEngine.CalculateBlackBoxLadder(scopeMarket, mixedScopePort, [0, 1], 0.05, DeterministicBinary64.PolicyId, captureDiagnostics: true);
        var scopeAc = FtrSoaEngine.CalculateLinearAcceleratedLadder(scopeMarket, mixedScopePort, [0, 1], 0.05, DeterministicBinary64.PolicyId, captureDiagnostics: true);
        var scopeOptOnlyBase = FtrSoaEngine.EvaluateBase(scopeMarket, optOnlyScopePort, DeterministicBinary64.PolicyId);

        var bbDiagEntry = scopeBb.TryGetDiagnosticEntry(0, 0);
        var acDiagEntry = scopeAc.TryGetDiagnosticEntry(0, 0);
        Require(bbDiagEntry is not null && !bbDiagEntry.IsOptionOnlySubBook, "BlackBox diagnostic must have IsOptionOnlySubBook == false");
        Require(acDiagEntry is not null && acDiagEntry.IsOptionOnlySubBook, "Accelerated diagnostic must have IsOptionOnlySubBook == true");
        Require(BitConverter.DoubleToInt64Bits(bbDiagEntry!.Diagnostic.Base) == BitConverter.DoubleToInt64Bits(scopeBb.BookBasePv[0]),
            "BlackBox diagnostic Base must match full book Base PV");
        Require(BitConverter.DoubleToInt64Bits(acDiagEntry!.Diagnostic.Base) == BitConverter.DoubleToInt64Bits(scopeOptOnlyBase.BookBasePv[0]),
            "Accelerated diagnostic Base must match option-only sub-book Base PV");
        Require(Math.Abs(acDiagEntry.Diagnostic.Base - scopeAc.BookBasePv[0]) > 1000.0,
            "Mixed book full Base PV and option-only sub-book Base PV must be distinctly separated");
        double expectedLinearDelta = 500.0 * 0.98;
        RequireClose(acDiagEntry.Diagnostic.Delta + expectedLinearDelta, scopeAc.GetDelta(0, 0), 1e-11, 1e-12,
            "Accelerated option diagnostic delta + linear adjoint delta must equal total accelerated delta");

        // (6) Widened long BookFactorPairsCompared check.
        var scopeVerify = FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(scopeMarket, mixedScopePort, [0, 1], 0.05, DeterministicBinary64.PolicyId);
        long verifiedPairs = scopeVerify.BookFactorPairsCompared;
        Require(verifiedPairs == 2L, $"expected 2L pairs compared, got {verifiedPairs}");

        // (7) Extreme bumpSize denominator overflow/underflow refusals (1e200 and 1e-200 -> risk_bump).
        foreach (double badBump in new[] { 1e200, 1e-200 })
        {
            ExpectMarketError(
                () => FtrSoaEngine.CalculateBlackBoxLadder(scopeMarket, mixedScopePort, [0], badBump, DeterministicBinary64.PolicyId),
                "risk_bump", $"BlackBox extreme bumpSize={badBump:E1}");
            ExpectMarketError(
                () => FtrSoaEngine.CalculateLinearAcceleratedLadder(scopeMarket, mixedScopePort, [0], badBump, DeterministicBinary64.PolicyId),
                "risk_bump", $"Accelerated extreme bumpSize={badBump:E1}");
            ExpectMarketError(
                () => FtrSoaEngine.CalculateFullLinearAcceleratedLadder(scopeMarket, mixedScopePort, badBump, DeterministicBinary64.PolicyId),
                "risk_bump", $"FullAccelerated extreme bumpSize={badBump:E1}");
        }

        // (8) Blind-spot coverage: KirkSpreadOption with NYISO Sign == -1, Bachelier outright (SourcePoint == -1),
        //     Bachelier at tau == 0.0 (ITM & OTM intrinsic), and Kirk refusal at tau == 0.0.
        var optEdgeMarket = MarketSlabView.Create(scopeSlab, scopeDag, [0.98],
            spreadVols: [10.0, 10.0, 12.0, 0.0],
            taus: [0.5, 0.0, 0.0, 0.5],
            strikes: [50.0, 5.0, 15.0, 2.0],
            optionRights: [OptionRight.Call, OptionRight.Call, OptionRight.Call, OptionRight.Call],
            kirkLongVols: [0.0, 0.0, 0.0, 0.35],
            kirkShortVols: [0.0, 0.0, 0.0, 0.25],
            kirkCorrelations: [0.0, 0.0, 0.0, 0.65]);

        // (8a) KirkSpreadOption with Sign == -1 (NYISO): swaps long=pSrc(48), short=pSink(55)!
        //      Use distinct prices so long=62, short=45 for clear ITM + time value.
        var nyisoSlab = EncodeDoubleSlab(scopeTopo, [45.0, 62.0]); // sink=45, src=62 -> Sign=-1 => long=62, short=45!
        var nyisoMarket = MarketSlabView.Create(nyisoSlab, scopeDag, [0.98],
            taus: [0.5, 0.0], strikes: [2.0, 2.0], optionRights: [OptionRight.Call, OptionRight.Call],
            kirkLongVols: [0.35, 0.35], kirkShortVols: [0.25, 0.25], kirkCorrelations: [0.65, 0.65]);
        var nyisoKirkPort = PortfolioSoa.Build(2, 1,
            [new FtrLegSpec(MakeId(9230), book0, 0, 1, 75.0, -1, FtrLegKind.KirkSpreadOption, 0)]);
        var nyisoRun = FtrSoaEngine.CalculateBlackBoxLadder(nyisoMarket, nyisoKirkPort, [0, 1], 0.05, DeterministicBinary64.PolicyId);
        double expNyisoBase = DeterministicBinary64.KirkSpreadCallPrice(62.0, 45.0, 2.0, 0.35, 0.25, 0.65, 0.5, 0.98) * 75.0;
        double expNyisoUpSink = DeterministicBinary64.KirkSpreadCallPrice(62.0, 45.05, 2.0, 0.35, 0.25, 0.65, 0.5, 0.98) * 75.0;
        double expNyisoDnSink = DeterministicBinary64.KirkSpreadCallPrice(62.0, 44.95, 2.0, 0.35, 0.25, 0.65, 0.5, 0.98) * 75.0;
        double expNyisoUpSrc = DeterministicBinary64.KirkSpreadCallPrice(62.05, 45.0, 2.0, 0.35, 0.25, 0.65, 0.5, 0.98) * 75.0;
        double expNyisoDnSrc = DeterministicBinary64.KirkSpreadCallPrice(61.95, 45.0, 2.0, 0.35, 0.25, 0.65, 0.5, 0.98) * 75.0;
        Require(BitConverter.DoubleToInt64Bits(nyisoRun.BookBasePv[0]) == BitConverter.DoubleToInt64Bits(expNyisoBase),
            "Kirk Sign=-1 base PV must match KirkSpreadCallPrice(pSrc, pSink) bit-for-bit");
        RequireClose(nyisoRun.GetDelta(0, 0), (expNyisoUpSink - expNyisoDnSink) / 0.10, 1e-11, 1e-12, "Kirk Sign=-1 sink (short) delta");
        Require(nyisoRun.GetDelta(0, 0) < 0.0, "Kirk Sign=-1 sink is short leg -> delta must be negative");
        RequireClose(nyisoRun.GetDelta(1, 0), (expNyisoUpSrc - expNyisoDnSrc) / 0.10, 1e-11, 1e-12, "Kirk Sign=-1 src (long) delta");
        Require(nyisoRun.GetDelta(1, 0) > 0.0, "Kirk Sign=-1 src is long leg -> delta must be positive");
        Require(FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(nyisoMarket, nyisoKirkPort, [0, 1], 0.05, DeterministicBinary64.PolicyId).Passed,
            "Kirk Sign=-1 accelerator parity");

        // (8b) KirkSpreadOption at tau == 0.0 MUST refuse with spread_option_inputs.
        var kirkZeroTauPort = PortfolioSoa.Build(2, 1,
            [new FtrLegSpec(MakeId(9231), book0, 0, 1, 75.0, -1, FtrLegKind.KirkSpreadOption, 1)]);
        ExpectMarketError(
            () => FtrSoaEngine.EvaluateBase(nyisoMarket, kirkZeroTauPort, DeterministicBinary64.PolicyId),
            "spread_option_inputs", "KirkSpreadOption tau == 0.0 refusal");

        // (8c) BachelierSpreadOption outright (SourcePoint == -1, both +1 and -1 sign) reconciled against LatticeDecimal oracle!
        var bachOutPort = PortfolioSoa.Build(2, 1,
            [new FtrLegSpec(MakeId(9232), book0, 0, -1, 60.0, +1, FtrLegKind.BachelierSpreadOption, 0)]);
        var bachOutRun = FtrSoaEngine.CalculateBlackBoxLadder(optEdgeMarket, bachOutPort, [0, 1], 0.01, DeterministicBinary64.PolicyId);
        var bachOutOracle = BachelierClosedFormLatticeOracle(OptionRight.Call, 55.0, 50.0, 10.0, 0.5, 0.98);
        RequireClose(bachOutRun.BookBasePv[0], 60.0 * bachOutOracle.Price, 1e-10, 1e-12, "Bachelier outright Base PV");
        RequireClose(bachOutRun.GetDelta(0, 0), 60.0 * bachOutOracle.DeltaSpread, 1e-4, 1e-5, "Bachelier outright Delta");
        RequireClose(bachOutRun.GetGamma(0, 0), 60.0 * bachOutOracle.GammaSpread, 1e-3, 1e-4, "Bachelier outright Gamma");
        Require(bachOutRun.GetDelta(1, 0) == 0.0 && bachOutRun.GetGamma(1, 0) == 0.0, "Bachelier outright unrelated node zero sensitivity");

        // (8d) BachelierSpreadOption at tau == 0.0: exact ITM intrinsic (7 - 5) * 0.98 * 100 and exact OTM 0.0!
        var bachZeroTauPort = PortfolioSoa.Build(2, 1,
        [
            new FtrLegSpec(MakeId(9233), book0, 0, 1, 100.0, +1, FtrLegKind.BachelierSpreadOption, 1), // spread=7, K=5 -> ITM intrinsic 2*0.98*100 = 196
            new FtrLegSpec(MakeId(9234), book0, 0, 1, 100.0, +1, FtrLegKind.BachelierSpreadOption, 2)  // spread=7, K=15 -> OTM intrinsic 0
        ]);
        var bachZeroTauRun = FtrSoaEngine.CalculateBlackBoxLadder(optEdgeMarket, bachZeroTauPort, [0, 1], 0.05, DeterministicBinary64.PolicyId);
        RequireClose(bachZeroTauRun.BookBasePv[0], 2.0 * 0.98 * 100.0, 1e-12, 1e-12, "Bachelier tau==0 intrinsic Base PV");
        RequireClose(bachZeroTauRun.GetDelta(0, 0), 100.0 * 0.98, 1e-11, 1e-12, "Bachelier tau==0 ITM sink delta");
        RequireClose(bachZeroTauRun.GetDelta(1, 0), -100.0 * 0.98, 1e-11, 1e-12, "Bachelier tau==0 ITM src delta");
        RequireClose(bachZeroTauRun.GetGamma(0, 0), 0.0, 1e-10, 1e-12, "Bachelier tau==0 ITM away-from-strike gamma");
    }

    private static (MarketSlabView Market, PortfolioSoa Portfolio, CurveGridTopology Topo) BuildMixedTestFixture()
    {
        var (m, p, t, _) = BuildMixedTestFixtureWithLegs();
        return (m, p, t);
    }

    private static (MarketSlabView Market, PortfolioSoa Portfolio, CurveGridTopology Topo, FtrLegSpec[] Legs) BuildMixedTestFixtureWithLegs()
    {
        var tenors = MonthlyTenors(2027, 1, 3);
        var nodes = new List<CurveTopologyNode>
        {
            new("HUB_0", -1, CurveDagOpCode.DirectQuote),
            new("HUB_1", -1, CurveDagOpCode.DirectQuote),
            new("ZONE_0", 0, CurveDagOpCode.AddSpread),
            new("ZONE_1", 0, CurveDagOpCode.AddSpread),
            new("ZONE_2", 1, CurveDagOpCode.AddSpread),
            new("ZONE_3", 1, CurveDagOpCode.MultiplyScale, 1_040_000L) // 1.04x HUB_1 + basis
        };
        for (int p = 0; p < 12; p++)
        {
            int zone = 2 + (p % 4);
            if (p == 5)
                nodes.Add(new($"PNODE_{p}", zone, CurveDagOpCode.MultiplyScale, 980_000L)); // 0.98x zone + basis
            else
                nodes.Add(new($"PNODE_{p}", zone, CurveDagOpCode.AddSpread));
        }

        var topo = CurveTopologyCodec.Build(nodes, tenors);
        var dag = CurveDagSoa.FromTopology(topo);

        var rng = new Random(777);
        var values = new double?[topo.PointCount];
        for (int n = 0; n < topo.NodeCount; n++)
        {
            for (int t = 0; t < topo.TenorCount; t++)
            {
                double v = n < 2
                    ? 45.0 + n * 5.0 + t * 2.0
                    : Math.Round((rng.NextDouble() - 0.5) * 6.0, 2);
                values[topo.PointIndex(n, t)] = v;
            }
        }
        var slab = EncodeDoubleSlab(topo, values);

        var books = new[] { MakeId(6001), MakeId(6002), MakeId(6003), MakeId(6004) };
        const int legCount = 120;
        var legs = new FtrLegSpec[legCount];
        var spreadVols = new List<double>();
        var taus = new List<double>();
        var strikes = new List<double>();
        var rights = new List<OptionRight>();
        var longVols = new List<double>();
        var shortVols = new List<double>();
        var corrs = new List<double>();

        for (int i = 0; i < legCount; i++)
        {
            int t = i % topo.TenorCount;
            int sinkNode = 6 + (i % 12);
            int srcNode = (i % 15 == 0) ? -1 : 6 + ((i * 5 + 3) % 12);
            if (i % 17 == 0) srcNode = sinkNode; // self-spread edge case!
            int sinkPt = topo.PointIndex(sinkNode, t);
            int srcPt = srcNode >= 0 ? topo.PointIndex(srcNode, t) : -1;
            double scale = Math.Round((rng.NextDouble() - 0.3) * 500.0 + 100.0, 2);
            sbyte sign = (i % 3 == 0) ? (sbyte)-1 : (sbyte)+1;
            var book = books[i % books.Length];

            FtrLegKind kind;
            int optIdx = -1;
            if (i % 6 == 1)
            {
                kind = FtrLegKind.BachelierSpreadOption;
                optIdx = strikes.Count;
                spreadVols.Add(6.0 + (i % 7) * 1.5);
                taus.Add(0.25 + t * 0.25);
                strikes.Add(-3.0 + (i % 9));
                rights.Add((i % 2 == 0) ? OptionRight.Call : OptionRight.Put);
                longVols.Add(0.0);
                shortVols.Add(0.0);
                corrs.Add(0.0);
            }
            else if (i % 12 == 2 && srcPt >= 0 && srcPt != sinkPt)
            {
                kind = FtrLegKind.KirkSpreadOption;
                optIdx = strikes.Count;
                spreadVols.Add(0.0);
                taus.Add(0.25 + t * 0.25);
                strikes.Add(2.0);
                rights.Add(OptionRight.Call);
                longVols.Add(0.30 + (i % 4) * 0.05);
                shortVols.Add(0.25 + (i % 3) * 0.05);
                corrs.Add(0.4 + (i % 5) * 0.1);
            }
            else
            {
                kind = FtrLegKind.LinearObligation;
            }
            legs[i] = new FtrLegSpec(MakeId(7000 + i), book, sinkPt, srcPt, scale, sign, kind, optIdx);
        }

        var market = MarketSlabView.Create(slab, dag, [0.995, 0.99, 0.985],
            spreadVols: CollectionsMarshal.AsSpan(spreadVols),
            taus: CollectionsMarshal.AsSpan(taus),
            strikes: CollectionsMarshal.AsSpan(strikes),
            optionRights: CollectionsMarshal.AsSpan(rights),
            kirkLongVols: CollectionsMarshal.AsSpan(longVols),
            kirkShortVols: CollectionsMarshal.AsSpan(shortVols),
            kirkCorrelations: CollectionsMarshal.AsSpan(corrs));
        var portfolio = PortfolioSoa.Build(topo.NodeCount, topo.TenorCount, legs);
        return (market, portfolio, topo, legs);
    }

    private static void RequireBitIdenticalLadders(FtrSoaLadderResult a, FtrSoaLadderResult b, string label, bool checkWorkCounters)
    {
        Require(a.BookIds.SequenceEqual(b.BookIds), $"{label}: BookIds mismatch");
        Require(a.ShockedPoints.SequenceEqual(b.ShockedPoints), $"{label}: ShockedPoints mismatch");
        Require(a.CancellationWarningCount == b.CancellationWarningCount, $"{label}: CancellationWarningCount mismatch ({a.CancellationWarningCount} vs {b.CancellationWarningCount})");
        if (checkWorkCounters)
            Require(a.Work == b.Work, $"{label}: WorkCounters mismatch ({a.Work} vs {b.Work})");

        for (int i = 0; i < a.BookBasePv.Length; i++)
            Require(BitConverter.DoubleToInt64Bits(a.BookBasePv[i]) == BitConverter.DoubleToInt64Bits(b.BookBasePv[i]), $"{label}: BasePV bit drift book {i}");

        Require(a.FactorEntryOffsets.SequenceEqual(b.FactorEntryOffsets), $"{label}: FactorEntryOffsets mismatch");
        Require(a.EntryBookIndices.SequenceEqual(b.EntryBookIndices), $"{label}: EntryBookIndices mismatch");
        for (int i = 0; i < a.NonZeroEntryCount; i++)
        {
            Require(BitConverter.DoubleToInt64Bits(a.EntryDeltas[i]) == BitConverter.DoubleToInt64Bits(b.EntryDeltas[i]),
                $"{label}: EntryDeltas[{i}] bit drift ({a.EntryDeltas[i]:R} vs {b.EntryDeltas[i]:R})");
            Require(BitConverter.DoubleToInt64Bits(a.EntryGammas[i]) == BitConverter.DoubleToInt64Bits(b.EntryGammas[i]),
                $"{label}: EntryGammas[{i}] bit drift ({a.EntryGammas[i]:R} vs {b.EntryGammas[i]:R})");
        }
    }

    // 9. Full FTR-Scale Release Benchmark (--p48d-bench):
    //    20,000 nodal curves (100 Hubs -> 400 Zones -> 19,500 PNodes) x 24 monthly tenors (480,000 curve points)
    //    + 50,000 FTR spreads (40,000 linear obligations + 10,000 Bachelier spread options) across 10 books.
    public static void RunBenchmark()
    {
        const int hubCount = 100;
        const int zoneCount = 400;
        const int pnodeCount = 19_500;
        const int nodeCount = hubCount + zoneCount + pnodeCount; // 20,000
        const int tenorCount = 24;
        const int pointCount = nodeCount * tenorCount; // 480,000
        const int bookCount = 10;
        const int linearCount = 40_000;
        const int optionCount = 10_000;
        const int totalSpreads = linearCount + optionCount; // 50,000
        const double bumpSize = 0.05;
        int cores = Environment.ProcessorCount;

        Console.WriteLine($"=== P48D Full FTR-Scale SoA Compute Kernel Benchmark ===");
        Console.WriteLine($"Host: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {cores} logical CPUs");
        Console.WriteLine($"Workload: {nodeCount:N0} nodal curves ({hubCount} Hubs -> {zoneCount} Zones -> {pnodeCount:N0} PNodes) x {tenorCount} tenors = {pointCount:N0} curve points");
        Console.WriteLine($"Portfolio: {totalSpreads:N0} FTR spreads ({linearCount:N0} linear obligations + {optionCount:N0} Bachelier spread options) across {bookCount} books");

        var tenors = MonthlyTenors(2027, 1, tenorCount);
        var nodes = new CurveTopologyNode[nodeCount];
        for (int h = 0; h < hubCount; h++)
            nodes[h] = new CurveTopologyNode($"HUB_{h:D3}", -1, CurveDagOpCode.DirectQuote);
        for (int z = 0; z < zoneCount; z++)
            nodes[hubCount + z] = new CurveTopologyNode($"ZONE_{z:D3}", z % hubCount, CurveDagOpCode.AddSpread);
        for (int p = 0; p < pnodeCount; p++)
            nodes[hubCount + zoneCount + p] = new CurveTopologyNode($"PNODE_{p:D5}", hubCount + (p % zoneCount), CurveDagOpCode.AddSpread);

        var sw = Stopwatch.StartNew();
        var encodedTopo = CurveTopologyCodec.EncodeWithDigest(nodes, tenors);
        var topoEncodeMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var topology = CurveTopologyCodec.Decode(encodedTopo.Payload.AsSpan(), encodedTopo.LayoutSha256.AsSpan());
        var topoDecodeMs = sw.Elapsed.TotalMilliseconds;

        // Build packed 480,000-point CurveGridSlab via CurveGridSlabCodec.
        var mask = new byte[(pointCount + 7) / 8];
        Array.Fill(mask, (byte)0xFF);
        var scaled = new long[pointCount];
        var rng = new Random(480000);
        for (int h = 0; h < hubCount; h++)
        {
            for (int t = 0; t < tenorCount; t++)
                scaled[h * tenorCount + t] = (40_000_000L + h * 150_000L + t * 500_000L);
        }
        for (int n = hubCount; n < nodeCount; n++)
        {
            for (int t = 0; t < tenorCount; t++)
                scaled[n * tenorCount + t] = (long)((rng.NextDouble() - 0.5) * 12_000_000.0);
        }

        sw.Restart();
        var encodedSlab = CurveGridSlabCodec.EncodeWithDigest(nodeCount, tenorCount, topology.LayoutSha256.AsSpan(), mask, scaled);
        var slabEncodeMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var slab = CurveGridSlabCodec.Decode(encodedSlab.Payload.AsSpan(), nodeCount, tenorCount, topology.LayoutSha256.AsSpan(), encodedSlab.PayloadSha256.AsSpan());
        var slabDecodeMs = sw.Elapsed.TotalMilliseconds;

        var discounts = new double[tenorCount];
        for (int t = 0; t < tenorCount; t++)
            discounts[t] = Math.Round(Math.Exp(-0.045 * (t + 1) / 12.0), 6);

        var books = Enumerable.Range(0, bookCount).Select(b => MakeId(90000 + b)).ToArray();
        var legs = new FtrLegSpec[totalSpreads];
        var spreadVols = new double[optionCount];
        var taus = new double[optionCount];
        var strikes = new double[optionCount];
        var rights = new OptionRight[optionCount];
        int pnodeOffset = hubCount + zoneCount;

        for (int i = 0; i < totalSpreads; i++)
        {
            int t = i % tenorCount;
            int bookIdx = i % bookCount;
            int sinkNode = pnodeOffset + rng.Next(pnodeCount);
            // 40% intra-hub spreads (to exercise real intra-hub cancellation skipping), 60% cross-hub spreads.
            int srcNode;
            if ((i % 5) < 2)
            {
                int sinkZone = (sinkNode - pnodeOffset) % zoneCount;
                int sinkHub = sinkZone % hubCount;
                int otherZone = sinkHub + rng.Next(zoneCount / hubCount) * hubCount;
                int k = rng.Next(pnodeCount / zoneCount);
                srcNode = pnodeOffset + k * zoneCount + otherZone;
                if (srcNode >= nodeCount) srcNode = pnodeOffset + otherZone;
                if (srcNode == sinkNode) srcNode = pnodeOffset + ((sinkNode - pnodeOffset + zoneCount) % pnodeCount);
            }
            else
            {
                srcNode = pnodeOffset + rng.Next(pnodeCount);
                if (srcNode == sinkNode) srcNode = pnodeOffset + ((sinkNode - pnodeOffset + 1) % pnodeCount);
            }

            double mwHours = 720.0 * (1.0 + rng.NextDouble() * 49.0);
            sbyte sign = (i % 7 == 0) ? (sbyte)-1 : (sbyte)+1; // NYISO -1 mix
            if (i < linearCount)
            {
                legs[i] = new FtrLegSpec(MakeId(100_000 + i), books[bookIdx],
                    topology.PointIndex(sinkNode, t), topology.PointIndex(srcNode, t),
                    mwHours, sign, FtrLegKind.LinearObligation);
            }
            else
            {
                int optIdx = i - linearCount;
                spreadVols[optIdx] = 4.0 + rng.NextDouble() * 14.0;
                taus[optIdx] = (t + 1) / 12.0;
                strikes[optIdx] = 0.0; // standard FTR option strike = 0
                rights[optIdx] = OptionRight.Call;
                legs[i] = new FtrLegSpec(MakeId(100_000 + i), books[bookIdx],
                    topology.PointIndex(sinkNode, t), topology.PointIndex(srcNode, t),
                    mwHours, sign, FtrLegKind.BachelierSpreadOption, optIdx);
            }
        }

        // Measure DAG build, MarketSlabView.Create (forward eval), and PortfolioSoa.Build.
        sw.Restart();
        var dag = CurveDagSoa.FromTopology(topology);
        var dagBuildMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var market = MarketSlabView.Create(slab, dag, discounts, spreadVols: spreadVols, taus: taus, strikes: strikes, optionRights: rights);
        var marketEvalMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var portfolio = PortfolioSoa.Build(nodeCount, tenorCount, legs);
        var portfolioBuildMs = sw.Elapsed.TotalMilliseconds;

        // 1,000-factor black-box sample: 100 Hubs (t=0) + 200 Zones (t=0..1) + 700 PNodes across tenors.
        var bbSamplePoints = new int[1000];
        for (int i = 0; i < 100; i++) bbSamplePoints[i] = topology.PointIndex(i, 0);
        for (int i = 0; i < 200; i++) bbSamplePoints[100 + i] = topology.PointIndex(hubCount + i, i % 2);
        for (int i = 0; i < 700; i++) bbSamplePoints[300 + i] = topology.PointIndex(pnodeOffset + i * 25, i % tenorCount);

        // Warm-up (JIT + tier-1 compilation) before measuring!
        _ = FtrSoaEngine.EvaluateBase(market, portfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: cores);
        _ = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, bbSamplePoints.AsSpan(0, 64), bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: cores, captureDiagnostics: false);
        _ = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, portfolio, bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: cores, captureDiagnostics: false);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memBefore = GC.GetTotalMemory(true);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);

        // 1. Base PV (median of 5 runs, both 1T and multi-core)
        double[] base1Samples = new double[5];
        double[] baseMtSamples = new double[5];
        FtrSoaBaseValuationResult? baseRes = null;
        for (int s = 0; s < 5; s++)
        {
            sw.Restart();
            baseRes = FtrSoaEngine.EvaluateBase(market, portfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: 1);
            base1Samples[s] = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            baseRes = FtrSoaEngine.EvaluateBase(market, portfolio, DeterministicBinary64.PolicyId, maxDegreeOfParallelism: cores);
            baseMtSamples[s] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(base1Samples);
        Array.Sort(baseMtSamples);

        // 2. Full 480,000-factor Accelerated Ladder (median of 3 runs, both 1T and multi-core)
        double[] accel1Samples = new double[3];
        double[] accelMTSamples = new double[3];
        FtrSoaLadderResult? accelRes = null;
        for (int s = 0; s < 3; s++)
        {
            sw.Restart();
            accelRes = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, portfolio, bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: 1, captureDiagnostics: false);
            accel1Samples[s] = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            accelRes = FtrSoaEngine.CalculateFullLinearAcceleratedLadder(market, portfolio, bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: cores, captureDiagnostics: false);
            accelMTSamples[s] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(accel1Samples);
        Array.Sort(accelMTSamples);

        // 3. 1,000-factor Black-Box Ladder (median of 3 runs, skip=true vs skip=false, multi-core)
        double[] bbSkipSamples = new double[3];
        double[] bbNoSkipSamples = new double[3];
        FtrSoaLadderResult? bbSkipRes = null;
        FtrSoaLadderResult? bbNoSkipRes = null;
        for (int s = 0; s < 3; s++)
        {
            sw.Restart();
            bbSkipRes = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, bbSamplePoints, bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: true, maxDegreeOfParallelism: cores, captureDiagnostics: false);
            bbSkipSamples[s] = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            bbNoSkipRes = FtrSoaEngine.CalculateBlackBoxLadder(market, portfolio, bbSamplePoints, bumpSize, DeterministicBinary64.PolicyId, enableCancellationSkipping: false, maxDegreeOfParallelism: cores, captureDiagnostics: false);
            bbNoSkipSamples[s] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(bbSkipSamples);
        Array.Sort(bbNoSkipSamples);
        var bbSkipMs = bbSkipSamples[1];
        var bbNoSkipMs = bbNoSkipSamples[1];

        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        long memAfter = GC.GetTotalMemory(false);
        long rssBytes = Process.GetCurrentProcess().WorkingSet64;

        // Independent oracle spot-check OUTSIDE timing: VerifyAcceleratorAgainstBlackBox on 10 sampled hubs/zones/pnodes x 10 books = 100 pairs.
        int[] oracleSample = [
            topology.PointIndex(0, 0), topology.PointIndex(1, 0), topology.PointIndex(50, 12),
            topology.PointIndex(hubCount + 0, 0), topology.PointIndex(hubCount + 10, 5), topology.PointIndex(hubCount + 200, 18),
            topology.PointIndex(pnodeOffset + 0, 0), topology.PointIndex(pnodeOffset + 100, 1), topology.PointIndex(pnodeOffset + 5000, 10),
            topology.PointIndex(pnodeOffset + 19_499, 23)
        ];
        var oracleReport = FtrSoaEngine.VerifyAcceleratorAgainstBlackBox(
            market, portfolio, oracleSample, bumpSize, DeterministicBinary64.PolicyId,
            deltaAbsTol: 1e-4, deltaRelTol: 1e-7, gammaAbsTol: 1e-3, gammaRelTol: 1e-5,
            enableCancellationSkipping: true, maxDegreeOfParallelism: cores, throwOnMismatch: true);
        RequireBitIdenticalLadders(bbSkipRes!, bbNoSkipRes!, "benchmark 1000-factor skip vs no-skip", checkWorkCounters: false);

        Console.WriteLine($"Topology ({encodedTopo.Payload.Length:N0} B): encode={topoEncodeMs:F2} ms, decode+sha256={topoDecodeMs:F2} ms");
        Console.WriteLine($"Slab ({encodedSlab.Payload.Length:N0} B): encode={slabEncodeMs:F2} ms, decode+sha256={slabDecodeMs:F2} ms");
        Console.WriteLine($"Build: CurveDagSoa={dagBuildMs:F2} ms, MarketSlabView(480k fwd eval)={marketEvalMs:F2} ms, PortfolioSoa(50k legs)={portfolioBuildMs:F2} ms");
        Console.WriteLine($"Base PV (50k spreads, 10 books): 1T median={base1Samples[2]:F2} ms, {cores}T median={baseMtSamples[2]:F2} ms (target < 50 ms) | UnitEvals={baseRes!.Work.UnitEvals:N0}, SideEvals={baseRes.Work.SideEvals:N0}");
        Console.WriteLine($"Full 480k-factor Accelerated Ladder: 1T median={accel1Samples[1]:F2} ms, {cores}T median={accelMTSamples[1]:F2} ms (target < 500 ms) | NNZ={accelRes!.NonZeroEntryCount:N0}, CurveEvals={accelRes.Work.CurveEvals:N0}, UnitEvals={accelRes.Work.UnitEvals:N0}, SkippedCancellations={accelRes.Work.SkippedCancellations:N0}");
        Console.WriteLine($"1,000-factor Black-Box Ladder ({cores}T, median of 3): skip=true {bbSkipMs:F2} ms (UnitEvals={bbSkipRes!.Work.UnitEvals:N0}, SkippedCancellations={bbSkipRes.Work.SkippedCancellations:N0}) vs skip=false {bbNoSkipMs:F2} ms (UnitEvals={bbNoSkipRes!.Work.UnitEvals:N0}) — bit-for-bit identical!");
        Console.WriteLine($"Oracle verification (10 sampled hubs/zones/pnodes x 10 books = {oracleReport.BookFactorPairsCompared} pairs): PASS (maxRelDelta={oracleReport.MaxRelDeltaDiff:E2}, maxRelGamma={oracleReport.MaxRelGammaDiff:E2}, maxBaseDiff={oracleReport.MaxBasePvDiff:E2})");
        Console.WriteLine($"Memory: heapDelta={(memAfter - memBefore) / (1024.0 * 1024.0):F2} MiB, totalAllocAcrossAllRuns={(allocAfter - allocBefore) / (1024.0 * 1024.0):F2} MiB, processWorkingSet={rssBytes / (1024.0 * 1024.0):F2} MiB");
    }
}
