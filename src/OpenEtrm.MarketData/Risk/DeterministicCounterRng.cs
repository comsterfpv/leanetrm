using System.Runtime.CompilerServices;

namespace OpenEtrm.MarketData.Risk;

// Stateless, pure counter-based deterministic random number generator (Philox-4x32-10)
// paired with pure IEEE-754 binary64 Marsaglia polar normal variate generation using
// DeterministicBinary64.Log and hardware IEEE-754 Math.Sqrt (zero platform libm calls).
// Every variate is uniquely addressed by (seed, stream, pathIndex, pairIndex), guaranteeing
// bit-for-bit identical draws across arbitrary thread counts, scheduling orders and CPU
// architectures (x86_64 and arm64).
public static class DeterministicCounterRng
{
    public const string GeneratorPolicyId = "philox4x32_10_polar_ieee754_v1";

    // Standard Philox-4x32-10 multipliers and Weyl key-schedule constants.
    private const uint Mul0 = 0xD251_1F53u;
    private const uint Mul1 = 0xCD9E_8D57u;
    private const uint Weyl0 = 0x9E37_79B9u;
    private const uint Weyl1 = 0xBB67_AE85u;

    // 2^-51 maps 52-bit symmetric cell midpoints (u52 + 0.5) cleanly onto (-1, 1) with exact zero symmetry.
    private const double InvTwoPow51 = 1.0 / 2_251_799_813_685_248.0;
    private const uint MaxPolarAttempts = 128u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (ulong Low, ulong High) NextUInt64Pair(
        ulong seed,
        uint stream,
        uint counter0,
        uint counter1,
        uint attempt = 0u)
    {
        var c0 = counter0;
        var c1 = counter1;
        var c2 = stream;
        var c3 = attempt;
        var k0 = (uint)seed;
        var k1 = (uint)(seed >> 32);

        for (var round = 0; round < 10; round++)
        {
            var p0 = (ulong)Mul0 * c0;
            var p1 = (ulong)Mul1 * c2;
            c0 = (uint)(p1 >> 32) ^ c1 ^ k0;
            c1 = (uint)p1;
            c2 = (uint)(p0 >> 32) ^ c3 ^ k1;
            c3 = (uint)p0;
            k0 += Weyl0;
            k1 += Weyl1;
        }

        return (((ulong)c1 << 32) | c0, ((ulong)c3 << 32) | c2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (double Z0, double Z1) NextStandardNormalPair(
        ulong seed,
        uint stream,
        int pathIndex,
        int pairIndex)
    {
        if (pathIndex < 0 || pairIndex < 0)
            throw new MarketDataException("risk_monte_carlo_numeric",
                "Counter-based normal variate coordinates must be nonnegative.");

        var c0 = (uint)pathIndex;
        var c1 = (uint)pairIndex;
        for (var attempt = 0u; attempt < MaxPolarAttempts; attempt++)
        {
            var (lo, hi) = NextUInt64Pair(seed, stream, c0, c1, attempt);
            var x = ((double)(lo >> 12) + 0.5) * InvTwoPow51 - 1.0;
            var y = ((double)(hi >> 12) + 0.5) * InvTwoPow51 - 1.0;
            var radiusSq = x * x + y * y;
            if (radiusSq > 0.0 && radiusSq < 1.0)
            {
                var scale = Math.Sqrt(-2.0 * DeterministicBinary64.Log(radiusSq) / radiusSq);
                return (x * scale, y * scale);
            }
        }

        throw new MarketDataException("risk_monte_carlo_numeric",
            "Bounded polar rejection sampling did not produce a finite normal variate pair.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double NextStandardNormal(ulong seed, uint stream, int pathIndex, int drawIndex)
    {
        if (drawIndex < 0)
            throw new MarketDataException("risk_monte_carlo_numeric",
                "Counter-based normal draw index must be nonnegative.");
        var (z0, z1) = NextStandardNormalPair(seed, stream, pathIndex, drawIndex >> 1);
        return (drawIndex & 1) == 0 ? z0 : z1;
    }

    public static void FillStandardNormals(ulong seed, uint stream, int pathIndex, Span<double> destination)
    {
        if (pathIndex < 0)
            throw new MarketDataException("risk_monte_carlo_numeric",
                "Counter-based normal path index must be nonnegative.");
        var n = destination.Length;
        var pairs = n >> 1;
        for (var pair = 0; pair < pairs; pair++)
        {
            var (z0, z1) = NextStandardNormalPair(seed, stream, pathIndex, pair);
            destination[pair << 1] = z0;
            destination[(pair << 1) | 1] = z1;
        }
        if ((n & 1) != 0)
        {
            var (z0, _) = NextStandardNormalPair(seed, stream, pathIndex, pairs);
            destination[n - 1] = z0;
        }
    }
}
