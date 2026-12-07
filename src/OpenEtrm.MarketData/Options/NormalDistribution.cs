using System.Numerics;

namespace OpenEtrm.MarketData.Options;

// Project-owned standard normal distribution. The integral of exp(-t²/2) is
// evaluated by its Taylor series with 90 fractional digits before rounding to
// LatticeDecimal's 30. At |x| < 12 cancellation consumes fewer than 33 digits;
// the omitted tails at 12 are below 2e-33. Inversion bisects the wide integral,
// not the rounded CDF, so probabilities down to 1e-30 retain meaningful roots.
public static class NormalDistribution
{
    public const string ImplementationId = "normal_decimal_taylor_bisection_v1";
    public static LatticeDecimal Cdf(LatticeDecimal x) => LatticeDecimal.NormalCdf(x);
    public static LatticeDecimal Pdf(LatticeDecimal x) => LatticeDecimal.NormalPdf(x);
    public static LatticeDecimal Inverse(LatticeDecimal probability) => LatticeDecimal.NormalInverse(probability);
}

public readonly partial record struct LatticeDecimal
{
    private static readonly BigInteger NormalScale = BigInteger.Pow(10, 90);
    private static readonly BigInteger NormalGuard = BigInteger.Pow(10, 60);
    // 1/sqrt(2*pi), rounded at 90 fractional digits.
    private static readonly BigInteger NormalDensity = BigInteger.Parse(
        "398942280401432677939946059934381868475858631164934657665925829670657925899301838501252334");

    private static BigInteger NormalWide(LatticeDecimal x)
    {
        var negative = x.scaled.Sign < 0;
        var value = BigInteger.Abs(x.scaled);
        if (value >= 12 * Scale) return negative ? BigInteger.Zero : NormalScale;
        var wide = value * NormalGuard;
        var square = Round(wide * wide, 2 * NormalScale);
        var term = wide;
        var sum = wide;
        // Integrate each exponential term: (-1)^n*x^(2n+1)/(2^n*n!*(2n+1)).
        for (var n = 1; n <= 600; n++)
        {
            term = -Round(term * square, NormalScale * n);
            if (term.IsZero) break;
            sum += Round(term, 2 * n + 1);
        }
        var cdf = NormalScale / 2 + Round(sum * NormalDensity, NormalScale);
        return negative ? NormalScale - cdf : cdf;
    }

    // Evaluates phi(x) = (1/sqrt(2*pi)) * exp(-x^2/2) at 90 fractional digits by
    // summing exp(+x^2/2) with strictly positive terms (zero cancellation) and inverting.
    private static BigInteger NormalPdfWide(LatticeDecimal x)
    {
        var value = BigInteger.Abs(x.scaled);
        if (value >= 12 * Scale) return BigInteger.Zero;
        if (value.IsZero) return NormalDensity;
        var wide = value * NormalGuard;
        var y = Round(wide * wide, 2 * NormalScale);
        var term = NormalScale;
        var expPos = NormalScale;
        for (var n = 1; n <= 600; n++)
        {
            term = Round(term * y, NormalScale * n);
            if (term.IsZero) break;
            expPos += term;
        }
        return Round(NormalDensity * NormalScale, expPos);
    }

    internal static LatticeDecimal NormalCdf(LatticeDecimal x) => new(Round(NormalWide(x), NormalGuard));

    internal static LatticeDecimal NormalPdf(LatticeDecimal x) => new(Round(NormalPdfWide(x), NormalGuard));

    // Evaluates exact Bachelier (normal) call unit price E[max(0, S + nu*Z)] = S*Phi(S/nu) + nu*phi(S/nu)
    // using 90 fractional guard digits so deep-OTM spreads stay strictly non-negative and accurate.
    internal static LatticeDecimal BachelierCallUnitPrice(LatticeDecimal forwardSpread, LatticeDecimal totalStdDev)
    {
        if (totalStdDev.scaled.Sign < 0)
            throw new MarketDataException("bachelier_inputs", "Normal spread standard deviation must be nonnegative.");
        if (totalStdDev.scaled.IsZero)
            return Max(forwardSpread, default);
        var tail = 12 * totalStdDev.scaled;
        if (forwardSpread.scaled <= -tail)
            return default;
        if (forwardSpread.scaled >= tail)
            return forwardSpread;
        var d = forwardSpread / totalStdDev;
        var cdfWide = NormalWide(d);
        var pdfWide = NormalPdfWide(d);
        var combined = forwardSpread.scaled * cdfWide + totalStdDev.scaled * pdfWide;
        if (combined.Sign <= 0)
            return default;
        return new(Round(combined, NormalScale));
    }

    internal static (LatticeDecimal UnitPrice, LatticeDecimal Delta, LatticeDecimal Gamma, LatticeDecimal Vega)
        BachelierCallEvaluate(LatticeDecimal forwardSpread, LatticeDecimal totalStdDev, LatticeDecimal sqrtT, LatticeDecimal discount)
    {
        if (totalStdDev.scaled.Sign < 0)
            throw new MarketDataException("bachelier_inputs", "Normal spread standard deviation must be nonnegative.");
        var half = Parse("0.5");
        if (totalStdDev.scaled.IsZero)
        {
            var intrinsic = Max(forwardSpread, default);
            var delta0 = forwardSpread.scaled.Sign > 0
                ? discount
                : forwardSpread.scaled.IsZero
                    ? discount * half
                    : default;
            return (discount * intrinsic, delta0, default, default);
        }
        var tail = 12 * totalStdDev.scaled;
        if (forwardSpread.scaled <= -tail)
            return (default, default, default, default);
        if (forwardSpread.scaled >= tail)
            return (discount * forwardSpread, discount, default, default);

        var d = forwardSpread / totalStdDev;
        var cdfWide = NormalWide(d);
        var pdfWide = NormalPdfWide(d);
        var combined = forwardSpread.scaled * cdfWide + totalStdDev.scaled * pdfWide;
        var undiscounted = combined.Sign <= 0 ? default : new LatticeDecimal(Round(combined, NormalScale));
        var delta = discount * new LatticeDecimal(Round(cdfWide, NormalGuard));
        var pdf = new LatticeDecimal(Round(pdfWide, NormalGuard));
        var gamma = pdf.scaled.IsZero ? default : discount * (pdf / totalStdDev);
        var vega = discount * sqrtT * pdf;
        return (discount * undiscounted, delta, gamma, vega);
    }

    internal static LatticeDecimal NormalInverse(LatticeDecimal p)
    {
        if (p.scaled <= 0 || p.scaled >= Scale)
            throw new MarketDataException("normal_probability", "A normal probability must be strictly between zero and one.");
        if (p.scaled * 2 == Scale) return default;
        // Solve the lower tail and reflect, preserving symmetry also in the tails.
        var reflect = p.scaled * 2 > Scale;
        var target = (reflect ? Scale - p.scaled : p.scaled) * NormalGuard;
        var low = new LatticeDecimal(-12 * Scale);
        var high = new LatticeDecimal(BigInteger.Zero);
        while (high.scaled - low.scaled > BigInteger.One)
        {
            var middle = new LatticeDecimal((low.scaled + high.scaled) / 2);
            if (NormalWide(middle) < target) low = middle; else high = middle;
        }
        var root = new LatticeDecimal(Round(low.scaled + high.scaled, 2));
        return reflect ? new(-root.scaled) : root;
    }
}
