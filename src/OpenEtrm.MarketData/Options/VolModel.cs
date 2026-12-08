using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using OpenEtrm.MarketData.Risk;

namespace OpenEtrm.MarketData.Options;

// LogMoneyness is ln(strike / forward); Volatility is a decimal fraction (0.012 = 1.2 points).
public sealed record SmilePoint(LatticeDecimal LogMoneyness, LatticeDecimal Volatility);

// Model-owned smile parameters:
// - Quadratic (smile_quadratic_log_moneyness_v1): vol(k) = A + B*k + C*k^2 (serializes { a, b, c }).
// - Raw SVI (smile_svi_raw_v1): w(k) = A + B*(Rho*(k - M) + sqrt((k - M)^2 + Sigma^2)), vol(k) = sqrt(w(k) / T)
//   (serializes { a, b, rho, m, sigma }).
public sealed record SmileParameters
{
    public LatticeDecimal A { get; init; }
    public LatticeDecimal B { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LatticeDecimal? C { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LatticeDecimal? Rho { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LatticeDecimal? M { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LatticeDecimal? Sigma { get; init; }

    public SmileParameters(LatticeDecimal a, LatticeDecimal b, LatticeDecimal c)
    {
        A = a;
        B = b;
        C = c;
    }

    [JsonConstructor]
    public SmileParameters(LatticeDecimal a, LatticeDecimal b, LatticeDecimal? c = null, LatticeDecimal? rho = null,
        LatticeDecimal? m = null, LatticeDecimal? sigma = null)
    {
        A = a;
        B = b;
        C = c;
        Rho = rho;
        M = m;
        Sigma = sigma;
    }

    public static SmileParameters Svi(LatticeDecimal a, LatticeDecimal b, LatticeDecimal rho, LatticeDecimal m, LatticeDecimal sigma) =>
        new(a, b, null, rho, m, sigma);
}

/// <summary>Model-declared shockable volatility parameter contract (D512 Increment 5 / D528; Increment 6 SVI).</summary>
public sealed record VolModelParameterSpec(
    string Name,
    string Label,
    string Measure,
    string MeasureLabel,
    ScenarioFactorUnit FactorUnit,
    string UnitLabelSuffix,
    ExactDecimal PerUnit,
    ExactDecimal MaxBumpSize,
    string? CollinearWithBasis);

public abstract record SmileFit;

// Residual = market volatility - fitted volatility at each input point.
public sealed record FittedSmile(SmileParameters Parameters, int Points, LatticeDecimal RmsResidual, LatticeDecimal MaxAbsResidual)
    : SmileFit;

// Code is vol_fit_insufficient_strikes or vol_fit_nonpositive.
public sealed record SmileGap(string Code) : SmileFit;

public interface IVolModel
{
    string Id { get; }
    bool RequiresYearFraction { get; }
    ImmutableArray<VolModelParameterSpec> Parameters { get; }
    bool HasValidParameters(SmileParameters parameters);
    VolModelParameterSpec RequireParameter(string name);
    SmileParameters ShiftParameter(SmileParameters parameters, string name, LatticeDecimal delta);
    SmileFit Fit(ImmutableArray<SmilePoint> points, LatticeDecimal? yearFraction = null);
    LatticeDecimal Evaluate(SmileParameters parameters, LatticeDecimal logMoneyness, LatticeDecimal? yearFraction = null);
    LatticeDecimal AtTheMoneyVolatility(SmileParameters parameters, LatticeDecimal? yearFraction = null);
    LatticeDecimal EvaluateTotalVariance(SmileParameters parameters, LatticeDecimal logMoneyness, LatticeDecimal yearFraction);
    (LatticeDecimal W, LatticeDecimal W1, LatticeDecimal W2) EvaluateTotalVarianceDerivatives(
        SmileParameters parameters, LatticeDecimal logMoneyness, LatticeDecimal yearFraction);
}

public static class VolModels
{
    public const string QuadraticLogMoneyness = "smile_quadratic_log_moneyness_v1";
    public const string SviRaw = "smile_svi_raw_v1";
    public static readonly ImmutableArray<string> Supported = [QuadraticLogMoneyness, SviRaw];

    public static bool IsSupported(string? id) => id is QuadraticLogMoneyness or SviRaw;

    public static IVolModel Require(string id) => id switch
    {
        QuadraticLogMoneyness => QuadraticSmile.Instance,
        SviRaw => RawSviSmile.Instance,
        _ => throw new MarketDataException("vol_model_unknown", $"Volatility model '{id}' is not supported.")
    };
}

// Shared deterministic linear solver over LatticeDecimal using partial pivoting.
internal static class VolLinearAlgebra
{
    private static readonly LatticeDecimal Zero = LatticeDecimal.Parse("0");
    private static readonly LatticeDecimal PivotEpsilon = LatticeDecimal.Parse("0.000000000000000000000001");

    public static LatticeDecimal Abs(LatticeDecimal value) => LatticeDecimal.Max(value, Zero - value);
    public static LatticeDecimal Min(LatticeDecimal a, LatticeDecimal b) => a.CompareTo(b) <= 0 ? a : b;

    public static bool TrySolve(LatticeDecimal[][] augmented, out LatticeDecimal[] solution)
    {
        var n = augmented.Length;
        solution = new LatticeDecimal[n];
        var m = new LatticeDecimal[n][];
        for (var r = 0; r < n; r++) m[r] = (LatticeDecimal[])augmented[r].Clone();

        for (var col = 0; col < n; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < n; r++)
                if (Abs(m[r][col]).CompareTo(Abs(m[pivot][col])) > 0) pivot = r;
            if (Abs(m[pivot][col]).CompareTo(PivotEpsilon) <= 0) return false;
            (m[col], m[pivot]) = (m[pivot], m[col]);
            for (var r = col + 1; r < n; r++)
            {
                var factor = m[r][col] / m[col][col];
                for (var c = col; c <= n; c++) m[r][c] -= factor * m[col][c];
            }
        }

        for (var r = n - 1; r >= 0; r--)
        {
            var rest = m[r][n];
            for (var c = r + 1; c < n; c++) rest -= m[r][c] * solution[c];
            solution[r] = rest / m[r][r];
        }
        return true;
    }
}

// Ordinary least squares of volatility on [1, k, k^2]. It needs five distinct
// strikes with at least one at k < 0 and one at k >= 0, and the fitted smile must
// stay positive over the observed range: at every point and at the vertex when
// the vertex lies inside it.
internal sealed class QuadraticSmile : IVolModel
{
    public static readonly QuadraticSmile Instance = new();

    private const int MinimumStrikes = 5;
    private static readonly LatticeDecimal Zero = LatticeDecimal.Parse("0");
    private static readonly LatticeDecimal Two = LatticeDecimal.Parse("2");
    private static readonly ExactDecimal PointUnit = ExactDecimal.Parse("0.01");
    private static readonly ExactDecimal One = ExactDecimal.Parse("1");
    private static readonly ExactDecimal Ten = ExactDecimal.Parse("10");

    public static readonly ImmutableArray<VolModelParameterSpec> DeclaredParameters =
    [
        new("a", "Level (a)", "vegaLevel", "Level vega (a)", ScenarioFactorUnit.AnnualizedVolatility, "vol pt", PointUnit, One, VolSurfaceShockDefault.Absolute),
        new("b", "Slope (b)", "vegaSlope", "Slope vega (b)", ScenarioFactorUnit.VolatilitySlope, "0.01 slope", PointUnit, Ten, null),
        new("c", "Curvature (c)", "vegaCurvature", "Curvature vega (c)", ScenarioFactorUnit.VolatilityCurvature, "0.01 curvature", PointUnit, Ten, null),
    ];

    public string Id => VolModels.QuadraticLogMoneyness;
    public bool RequiresYearFraction => false;
    public ImmutableArray<VolModelParameterSpec> Parameters => DeclaredParameters;

    public bool HasValidParameters(SmileParameters parameters) =>
        parameters is not null && parameters.C is not null && parameters.Rho is null && parameters.M is null && parameters.Sigma is null;

    public VolModelParameterSpec RequireParameter(string name)
    {
        foreach (var spec in DeclaredParameters)
            if (string.Equals(spec.Name, name, StringComparison.Ordinal)) return spec;
        throw new MarketDataException("vol_model_param",
            $"Volatility model '{Id}' does not declare shockable parameter '{name}'; choose one of: a, b, c.");
    }

    public SmileParameters ShiftParameter(SmileParameters parameters, string name, LatticeDecimal delta)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (!HasValidParameters(parameters))
            throw new MarketDataException("vol_surface_stale", $"Parameters do not match volatility model '{Id}'.");
        var cVal = parameters.C!.Value;
        return name switch
        {
            "a" => parameters.A + delta is var nextA && nextA.CompareTo(Zero) > 0
                ? new SmileParameters(nextA, parameters.B, cVal)
                : throw new MarketDataException("scenario_volatility", "Quadratic smile level 'a' must remain strictly positive under a parameter shift."),
            "b" => new SmileParameters(parameters.A, parameters.B + delta, cVal),
            "c" => new SmileParameters(parameters.A, parameters.B, cVal + delta),
            _ => throw new MarketDataException("vol_model_param",
                $"Volatility model '{Id}' does not declare shockable parameter '{name}'; choose one of: a, b, c.")
        };
    }

    public LatticeDecimal Evaluate(SmileParameters parameters, LatticeDecimal k, LatticeDecimal? yearFraction = null)
    {
        if (!HasValidParameters(parameters))
            throw new MarketDataException("vol_surface_stale", $"Parameters do not match volatility model '{Id}'.");
        return parameters.A + k * (parameters.B + k * parameters.C!.Value);
    }

    public LatticeDecimal AtTheMoneyVolatility(SmileParameters parameters, LatticeDecimal? yearFraction = null) =>
        Evaluate(parameters, Zero, yearFraction);

    public LatticeDecimal EvaluateTotalVariance(SmileParameters parameters, LatticeDecimal k, LatticeDecimal yearFraction)
    {
        if (yearFraction.CompareTo(Zero) <= 0)
            throw new MarketDataException("vol_surface_input", "Total variance evaluation requires a positive year fraction.");
        var vol = Evaluate(parameters, k);
        return vol * vol * yearFraction;
    }

    public (LatticeDecimal W, LatticeDecimal W1, LatticeDecimal W2) EvaluateTotalVarianceDerivatives(
        SmileParameters parameters, LatticeDecimal k, LatticeDecimal yearFraction)
    {
        if (yearFraction.CompareTo(Zero) <= 0)
            throw new MarketDataException("vol_surface_input", "Total variance evaluation requires a positive year fraction.");
        if (!HasValidParameters(parameters))
            throw new MarketDataException("vol_surface_stale", $"Parameters do not match volatility model '{Id}'.");
        var c = parameters.C!.Value;
        var sigma = parameters.A + k * (parameters.B + k * c);
        var sigma1 = parameters.B + Two * c * k;
        var sigma2 = Two * c;
        var w = yearFraction * sigma * sigma;
        var w1 = Two * yearFraction * sigma * sigma1;
        var w2 = Two * yearFraction * (sigma1 * sigma1 + sigma * sigma2);
        return (w, w1, w2);
    }

    public SmileFit Fit(ImmutableArray<SmilePoint> points, LatticeDecimal? yearFraction = null)
    {
        var strikes = points.Select(p => p.LogMoneyness).Distinct().ToArray();
        if (strikes.Length < MinimumStrikes || strikes.All(k => k.CompareTo(Zero) < 0) || strikes.All(k => k.CompareTo(Zero) >= 0))
            return new SmileGap("vol_fit_insufficient_strikes");

        var parameters = Solve(points);
        if (!Positive(parameters, strikes)) return new SmileGap("vol_fit_nonpositive");

        var residuals = points.Select(p => p.Volatility - Evaluate(parameters, p.LogMoneyness)).ToArray();
        var sumSquares = residuals.Aggregate(Zero, (sum, r) => sum + r * r);
        var rms = (sumSquares / LatticeDecimal.Parse(points.Length.ToString(CultureInfo.InvariantCulture))).Sqrt();
        var maxAbs = residuals.Aggregate(Zero, (max, r) => LatticeDecimal.Max(max, VolLinearAlgebra.Abs(r)));
        return new FittedSmile(parameters, points.Length, rms, maxAbs);
    }

    private bool Positive(SmileParameters p, LatticeDecimal[] strikes)
    {
        if (strikes.Any(k => Evaluate(p, k).CompareTo(Zero) <= 0)) return false;
        var c = p.C!.Value;
        if (c.CompareTo(Zero) == 0) return true;
        var vertex = Zero - p.B / (Two * c);
        var inside = vertex.CompareTo(strikes.Min()) >= 0 && vertex.CompareTo(strikes.Max()) <= 0;
        return !inside || Evaluate(p, vertex).CompareTo(Zero) > 0;
    }

    private static SmileParameters Solve(ImmutableArray<SmilePoint> points)
    {
        // Augmented normal equations: m[r][c] = sum k^(r+c), m[r][3] = sum k^r * vol.
        var m = new LatticeDecimal[3][];
        for (var r = 0; r < 3; r++)
        {
            m[r] = new LatticeDecimal[4];
            foreach (var p in points)
            {
                var power = LatticeDecimal.Parse("1");
                for (var i = 0; i < r; i++) power *= p.LogMoneyness;
                for (var c = 0; c < 3; c++)
                {
                    m[r][c] += power;
                    power *= p.LogMoneyness;
                }
            }
        }
        foreach (var p in points)
        {
            var power = LatticeDecimal.Parse("1");
            for (var r = 0; r < 3; r++)
            {
                m[r][3] += power * p.Volatility;
                power *= p.LogMoneyness;
            }
        }

        if (!VolLinearAlgebra.TrySolve(m, out var x))
            throw new MarketDataException("vol_surface_input", "Quadratic smile normal equations are singular.");
        return new SmileParameters(x[0], x[1], x[2]);
    }
}

// Gatheral Raw SVI total implied variance parameterization (D512 Increment 6):
//   w(k) = a + b * (rho * (k - m) + sqrt((k - m)^2 + sigma^2)),   vol(k) = sqrt(w(k) / T).
// Deterministic Zeliade quasi-explicit 3x3 weighted OLS reduction over (m, sigma) with
// 2D coarse-to-fine pattern search and bounded damped Gauss-Newton polish in pure LatticeDecimal.
internal sealed class RawSviSmile : IVolModel
{
    public static readonly RawSviSmile Instance = new();

    private const int MinimumStrikes = 5;
    private static readonly LatticeDecimal Zero = LatticeDecimal.Parse("0");
    private static readonly LatticeDecimal One = LatticeDecimal.Parse("1");
    private static readonly LatticeDecimal Two = LatticeDecimal.Parse("2");
    private static readonly LatticeDecimal Half = LatticeDecimal.Parse("0.5");
    private static readonly LatticeDecimal Quarter = LatticeDecimal.Parse("0.25");
    private static readonly LatticeDecimal RhoMax = LatticeDecimal.Parse("0.999");
    private static readonly LatticeDecimal MaxSlopeB = LatticeDecimal.Parse("1000000");
    private static readonly LatticeDecimal SigmaMin = LatticeDecimal.Parse("0.0001");
    private static readonly LatticeDecimal SigmaMax = LatticeDecimal.Parse("5");
    private static readonly LatticeDecimal VarianceFloor = LatticeDecimal.Parse("0.0000000001");
    private static readonly LatticeDecimal MinDiag = LatticeDecimal.Parse("0.000001");
    private static readonly LatticeDecimal StepStop = LatticeDecimal.Parse("0.00000001");
    private static readonly LatticeDecimal SseStop = LatticeDecimal.Parse("0.0000000000000000000001");
    private static readonly ExactDecimal PointUnit = ExactDecimal.Parse("0.01");
    private static readonly ExactDecimal MaxOne = ExactDecimal.Parse("1");
    private static readonly ExactDecimal MaxTwo = ExactDecimal.Parse("2");
    private static readonly ExactDecimal MaxFive = ExactDecimal.Parse("5");

    public static readonly ImmutableArray<VolModelParameterSpec> DeclaredParameters =
    [
        new("a", "Total variance level (a)", "vegaSviA", "SVI level vega (a)", ScenarioFactorUnit.TotalVariance, "0.01 total var", PointUnit, MaxOne, null),
        new("b", "Wing slope (b)", "vegaSviB", "SVI slope vega (b)", ScenarioFactorUnit.TotalVarianceSlope, "0.01 slope", PointUnit, MaxTwo, null),
        new("rho", "Skew rotation (rho)", "vegaSviRho", "SVI rotation vega (rho)", ScenarioFactorUnit.VolatilitySkewRotation, "0.01 rho", PointUnit, MaxOne, null),
        new("m", "Horizontal shift (m)", "vegaSviM", "SVI shift vega (m)", ScenarioFactorUnit.LogMoneyness, "0.01 log-moneyness", PointUnit, MaxFive, null),
        new("sigma", "Smoothness (sigma)", "vegaSviSigma", "SVI smoothness vega (sigma)", ScenarioFactorUnit.LogMoneyness, "0.01 smoothness", PointUnit, MaxFive, null),
    ];

    public string Id => VolModels.SviRaw;
    public bool RequiresYearFraction => true;
    public ImmutableArray<VolModelParameterSpec> Parameters => DeclaredParameters;

    public bool HasValidParameters(SmileParameters parameters)
    {
        if (parameters is null || parameters.C is not null || parameters.Rho is not { } rho ||
            parameters.M is null || parameters.Sigma is not { } sigma)
            return false;
        if (parameters.B.CompareTo(Zero) < 0 || sigma.CompareTo(Zero) <= 0 || VolLinearAlgebra.Abs(rho).CompareTo(One) >= 0)
            return false;
        var minW = parameters.A + parameters.B * sigma * (One - rho * rho).Sqrt();
        return minW.CompareTo(Zero) > 0;
    }

    public VolModelParameterSpec RequireParameter(string name)
    {
        foreach (var spec in DeclaredParameters)
            if (string.Equals(spec.Name, name, StringComparison.Ordinal)) return spec;
        throw new MarketDataException("vol_model_param",
            $"Volatility model '{Id}' does not declare shockable parameter '{name}'; choose one of: a, b, rho, m, sigma.");
    }

    public SmileParameters ShiftParameter(SmileParameters parameters, string name, LatticeDecimal delta)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (!HasValidParameters(parameters))
            throw new MarketDataException("vol_surface_stale", $"Parameters do not match volatility model '{Id}'.");
        var next = name switch
        {
            "a" => SmileParameters.Svi(parameters.A + delta, parameters.B, parameters.Rho!.Value, parameters.M!.Value, parameters.Sigma!.Value),
            "b" => SmileParameters.Svi(parameters.A, parameters.B + delta, parameters.Rho!.Value, parameters.M!.Value, parameters.Sigma!.Value),
            "rho" => SmileParameters.Svi(parameters.A, parameters.B, parameters.Rho!.Value + delta, parameters.M!.Value, parameters.Sigma!.Value),
            "m" => SmileParameters.Svi(parameters.A, parameters.B, parameters.Rho!.Value, parameters.M!.Value + delta, parameters.Sigma!.Value),
            "sigma" => SmileParameters.Svi(parameters.A, parameters.B, parameters.Rho!.Value, parameters.M!.Value, parameters.Sigma!.Value + delta),
            _ => throw new MarketDataException("vol_model_param",
                $"Volatility model '{Id}' does not declare shockable parameter '{name}'; choose one of: a, b, rho, m, sigma.")
        };
        if (!HasValidParameters(next))
            throw new MarketDataException("scenario_volatility",
                $"SVI parameter shift on '{name}' violated the Raw SVI domain (b >= 0, |rho| < 1, sigma > 0, minimum total variance > 0).");
        return next;
    }

    public LatticeDecimal Evaluate(SmileParameters parameters, LatticeDecimal k, LatticeDecimal? yearFraction = null)
    {
        var t = RequireYearFraction(yearFraction);
        var w = EvaluateTotalVariance(parameters, k, t);
        if (w.CompareTo(Zero) <= 0)
            throw new MarketDataException("vol_dynamics_nonpositive", "Raw SVI total variance must remain strictly positive.");
        return (w / t).Sqrt();
    }

    public LatticeDecimal AtTheMoneyVolatility(SmileParameters parameters, LatticeDecimal? yearFraction = null) =>
        Evaluate(parameters, Zero, yearFraction);

    public LatticeDecimal EvaluateTotalVariance(SmileParameters parameters, LatticeDecimal k, LatticeDecimal yearFraction)
    {
        _ = RequireYearFraction(yearFraction);
        if (!HasValidParameters(parameters))
            throw new MarketDataException("vol_surface_stale", $"Parameters do not match volatility model '{Id}'.");
        var u = k - parameters.M!.Value;
        var s = parameters.Sigma!.Value;
        var r = (u * u + s * s).Sqrt();
        return parameters.A + parameters.B * (parameters.Rho!.Value * u + r);
    }

    public (LatticeDecimal W, LatticeDecimal W1, LatticeDecimal W2) EvaluateTotalVarianceDerivatives(
        SmileParameters parameters, LatticeDecimal k, LatticeDecimal yearFraction)
    {
        _ = RequireYearFraction(yearFraction);
        if (!HasValidParameters(parameters))
            throw new MarketDataException("vol_surface_stale", $"Parameters do not match volatility model '{Id}'.");
        var u = k - parameters.M!.Value;
        var s = parameters.Sigma!.Value;
        var r = (u * u + s * s).Sqrt();
        var b = parameters.B;
        var rho = parameters.Rho!.Value;
        var w = parameters.A + b * (rho * u + r);
        var w1 = b * (rho + u / r);
        // Compute (s/r)^2 / r to avoid r^3 overflow on extreme far-wing probes.
        var sr = s / r;
        var w2 = b * sr * sr / r;
        return (w, w1, w2);
    }

    public SmileFit Fit(ImmutableArray<SmilePoint> points, LatticeDecimal? yearFraction = null)
    {
        var t = RequireYearFraction(yearFraction);
        var strikes = points.Select(p => p.LogMoneyness).Distinct().ToArray();
        if (strikes.Length < MinimumStrikes || strikes.All(k => k.CompareTo(Zero) < 0) || strikes.All(k => k.CompareTo(Zero) >= 0))
            return new SmileGap("vol_fit_insufficient_strikes");
        if (points.Any(p => p.Volatility.CompareTo(Zero) <= 0))
            return new SmileGap("vol_fit_nonpositive");

        var n = points.Length;
        var ks = new LatticeDecimal[n];
        var vols = new LatticeDecimal[n];
        var ws = new LatticeDecimal[n];
        var minVol = points[0].Volatility;
        for (var i = 0; i < n; i++)
        {
            ks[i] = points[i].LogMoneyness;
            vols[i] = points[i].Volatility;
            ws[i] = vols[i] * vols[i] * t;
            if (vols[i].CompareTo(minVol) < 0) minVol = vols[i];
        }
        // Normalized 1 / (2 * vol_i * T)^2 weights simplify to (minVol / vol_i)^2 in (0, 1], preventing 10^24 overflow.
        var weights = new LatticeDecimal[n];
        for (var i = 0; i < n; i++)
        {
            var ratio = minVol / vols[i];
            weights[i] = ratio * ratio;
        }

        var kMin = strikes.Min();
        var kMax = strikes.Max();
        var span = LatticeDecimal.Max(kMax - kMin, LatticeDecimal.Parse("0.2"));
        var mLo = kMin - Quarter * span;
        var mHi = kMax + Quarter * span;

        // Stage 1: Deterministic coarse 2D grid over (m, sigma) using closed-form Zeliade 3x3 WLS.
        LatticeDecimal[] sigmaFactors =
        [
            LatticeDecimal.Parse("0.04"), LatticeDecimal.Parse("0.1"), LatticeDecimal.Parse("0.2"),
            LatticeDecimal.Parse("0.4"), LatticeDecimal.Parse("0.8"), LatticeDecimal.Parse("1.5")
        ];
        const int mGridCount = 9;
        var mStep = (mHi - mLo) / LatticeDecimal.Parse((mGridCount - 1).ToString(CultureInfo.InvariantCulture));
        var candidates = new List<(SmileParameters Params, LatticeDecimal Sse)>();

        for (var mi = 0; mi < mGridCount; mi++)
        {
            var mVal = mLo + mStep * LatticeDecimal.Parse(mi.ToString(CultureInfo.InvariantCulture));
            foreach (var sf in sigmaFactors)
            {
                var sigVal = Clamp(span * sf, SigmaMin, SigmaMax);
                var solved = SolveInner(ks, vols, ws, weights, t, mVal, sigVal);
                candidates.Add(solved);
            }
        }

        // Keep top 2 distinct coarse seeds for deterministic 2D pattern refinement with total tie-breaking order.
        candidates.Sort((x, y) =>
        {
            var cmp = x.Sse.CompareTo(y.Sse);
            if (cmp != 0) return cmp;
            cmp = x.Params.M!.Value.CompareTo(y.Params.M!.Value);
            return cmp != 0 ? cmp : x.Params.Sigma!.Value.CompareTo(y.Params.Sigma!.Value);
        });
        var best = candidates[0];
        var second = candidates.Skip(1).FirstOrDefault(c =>
            VolLinearAlgebra.Abs(c.Params.M!.Value - best.Params.M!.Value).CompareTo(mStep * Half) > 0 ||
            VolLinearAlgebra.Abs(c.Params.Sigma!.Value - best.Params.Sigma!.Value).CompareTo(best.Params.Sigma!.Value * Quarter) > 0);

        best = RefinePattern(ks, vols, ws, weights, t, best, mStep, Half);
        if (second.Params is not null)
        {
            var refinedSecond = RefinePattern(ks, vols, ws, weights, t, second, mStep, Half);
            if (refinedSecond.Sse.CompareTo(best.Sse) < 0) best = refinedSecond;
        }

        // Stage 3: Bounded deterministic damped Gauss-Newton polish on exact implied-vol residuals.
        best = PolishGaussNewton(ks, vols, t, best);
        if (!HasValidParameters(best.Params)) return new SmileGap("vol_fit_nonpositive");

        var sumSquares = Zero;
        var maxAbs = Zero;
        for (var i = 0; i < n; i++)
        {
            var fitted = Evaluate(best.Params, ks[i], t);
            if (fitted.CompareTo(Zero) <= 0) return new SmileGap("vol_fit_nonpositive");
            var r = vols[i] - fitted;
            sumSquares += r * r;
            maxAbs = LatticeDecimal.Max(maxAbs, VolLinearAlgebra.Abs(r));
        }
        var rms = (sumSquares / LatticeDecimal.Parse(n.ToString(CultureInfo.InvariantCulture))).Sqrt();
        return new FittedSmile(best.Params, n, rms, maxAbs);
    }

    private (SmileParameters Params, LatticeDecimal Sse) RefinePattern(
        LatticeDecimal[] ks, LatticeDecimal[] vols, LatticeDecimal[] ws, LatticeDecimal[] weights,
        LatticeDecimal t, (SmileParameters Params, LatticeDecimal Sse) current,
        LatticeDecimal dm, LatticeDecimal dLogSig)
    {
        var cur = current;
        var m = cur.Params.M!.Value;
        var sig = cur.Params.Sigma!.Value;
        (int Dm, int Ds)[] dirs = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

        for (var iter = 0; iter < 22; iter++)
        {
            if (dm.CompareTo(StepStop) < 0 && dLogSig.CompareTo(StepStop) < 0) break;
            var improved = false;
            var expUp = dLogSig.Exp();
            var expDown = (Zero - dLogSig).Exp();
            foreach (var (sM, sS) in dirs)
            {
                var nextM = sM == 0 ? m : sM > 0 ? m + dm : m - dm;
                var nextSig = Clamp(sS == 0 ? sig : sS > 0 ? sig * expUp : sig * expDown, SigmaMin, SigmaMax);
                if (nextM == m && nextSig == sig) continue;
                var trial = SolveInner(ks, vols, ws, weights, t, nextM, nextSig);
                if (trial.Sse.CompareTo(cur.Sse) < 0)
                {
                    var gain = cur.Sse - trial.Sse;
                    cur = trial;
                    m = nextM;
                    sig = nextSig;
                    improved = true;
                    if (gain.CompareTo(SseStop) <= 0) return cur;
                    break;
                }
            }
            if (!improved)
            {
                dm *= Half;
                dLogSig *= Half;
            }
        }
        return cur;
    }

    private (SmileParameters Params, LatticeDecimal Sse) PolishGaussNewton(
        LatticeDecimal[] ks, LatticeDecimal[] vols, LatticeDecimal t,
        (SmileParameters Params, LatticeDecimal Sse) current)
    {
        var cur = current;
        var lambda = LatticeDecimal.Parse("0.001");
        var lambdaMin = LatticeDecimal.Parse("0.0000000001");
        var lambdaMax = LatticeDecimal.Parse("1000000");
        var ten = LatticeDecimal.Parse("10");
        var five = LatticeDecimal.Parse("5");
        var n = ks.Length;

        for (var iter = 0; iter < 16; iter++)
        {
            if (cur.Sse.CompareTo(SseStop) <= 0) break;
            var p = cur.Params;
            var a = p.A; var b = p.B; var rho = p.Rho!.Value; var m = p.M!.Value; var s = p.Sigma!.Value;

            // Build 5x6 augmented normal equations: (J^T J + lambda * diag) * delta = J^T r
            var h = new LatticeDecimal[5][];
            for (var rIdx = 0; rIdx < 5; rIdx++) h[rIdx] = new LatticeDecimal[6];
            var jRow = new LatticeDecimal[5];

            try
            {
                for (var i = 0; i < n; i++)
                {
                    var u = ks[i] - m;
                    var rad = (u * u + s * s).Sqrt();
                    var w = a + b * (rho * u + rad);
                    if (w.CompareTo(Zero) <= 0) return cur;
                    var volHat = (w / t).Sqrt();
                    var res = vols[i] - volHat;
                    var scale = One / (Two * volHat * t);

                    jRow[0] = scale;
                    jRow[1] = scale * (rho * u + rad);
                    jRow[2] = scale * (b * u);
                    jRow[3] = scale * (Zero - b * (rho + u / rad));
                    jRow[4] = scale * (b * s / rad);

                    for (var rIdx = 0; rIdx < 5; rIdx++)
                    {
                        h[rIdx][5] += jRow[rIdx] * res;
                        for (var cIdx = 0; cIdx < 5; cIdx++)
                            h[rIdx][cIdx] += jRow[rIdx] * jRow[cIdx];
                    }
                }

                for (var d = 0; d < 5; d++)
                    h[d][d] += lambda * LatticeDecimal.Max(h[d][d], MinDiag);

                if (VolLinearAlgebra.TrySolve(h, out var step))
                {
                    var candA = a + step[0];
                    var candB = b + step[1];
                    var candRho = rho + step[2];
                    var candM = m + step[3];
                    var candS = s + step[4];

                    if (candB.CompareTo(Zero) >= 0 && candB.CompareTo(MaxSlopeB) <= 0 &&
                        VolLinearAlgebra.Abs(candRho).CompareTo(RhoMax) <= 0 &&
                        candS.CompareTo(SigmaMin) >= 0 && candS.CompareTo(SigmaMax) <= 0)
                    {
                        var cand = SmileParameters.Svi(candA, candB, candRho, candM, candS);
                        if (HasValidParameters(cand))
                        {
                            var candSse = VolSse(cand, ks, vols, t);
                            if (candSse.CompareTo(cur.Sse) < 0)
                            {
                                var gain = cur.Sse - candSse;
                                cur = (cand, candSse);
                                lambda = LatticeDecimal.Max(lambda / five, lambdaMin);
                                if (gain.CompareTo(SseStop) <= 0) break;
                                continue;
                            }
                        }
                    }
                }
            }
            catch (MarketDataException ex) when (ex.Code is "numeric_range" or "numeric_division")
            {
                // Step overflowed fixed-point bounds; damp and retry cleanly.
            }

            lambda *= ten;
            if (lambda.CompareTo(lambdaMax) > 0) break;
        }
        return cur;
    }

    private (SmileParameters Params, LatticeDecimal Sse) SolveInner(
        LatticeDecimal[] ks, LatticeDecimal[] vols, LatticeDecimal[] ws, LatticeDecimal[] weights,
        LatticeDecimal t, LatticeDecimal m, LatticeDecimal sigma)
    {
        var n = ks.Length;
        var ys = new LatticeDecimal[n];
        var zs = new LatticeDecimal[n];
        var mat = new LatticeDecimal[3][];
        for (var r = 0; r < 3; r++) mat[r] = new LatticeDecimal[4];
        var sumW = Zero;
        var sumQw = Zero;

        for (var i = 0; i < n; i++)
        {
            var y = (ks[i] - m) / sigma;
            var z = (y * y + One).Sqrt();
            ys[i] = y;
            zs[i] = z;
            var q = weights[i];
            var w = ws[i];
            sumW += q;
            sumQw += q * w;

            LatticeDecimal[] phi = [One, y, z];
            for (var r = 0; r < 3; r++)
            {
                mat[r][3] += q * phi[r] * w;
                for (var c = 0; c < 3; c++)
                    mat[r][c] += q * phi[r] * phi[c];
            }
        }

        // Always-feasible flat fallback: b = 0, rho = 0, a = max(weighted mean w, floor).
        var flatA = LatticeDecimal.Max(sumQw / sumW, VarianceFloor);
        var flatParams = SmileParameters.Svi(flatA, Zero, Zero, m, sigma);
        var best = (Params: flatParams, Sse: VolSse(flatParams, ks, vols, t));

        void Consider(LatticeDecimal aVal, LatticeDecimal bVal, LatticeDecimal rhoVal)
        {
            if (bVal.CompareTo(Zero) < 0 || bVal.CompareTo(MaxSlopeB) > 0 || VolLinearAlgebra.Abs(rhoVal).CompareTo(RhoMax) > 0) return;
            try
            {
                var minW = aVal + bVal * sigma * (One - rhoVal * rhoVal).Sqrt();
                if (minW.CompareTo(VarianceFloor) < 0)
                    aVal += VarianceFloor - minW;
                var cand = SmileParameters.Svi(aVal, bVal, rhoVal, m, sigma);
                if (!HasValidParameters(cand)) return;
                var sse = VolSse(cand, ks, vols, t);
                if (sse.CompareTo(best.Sse) < 0) best = (cand, sse);
            }
            catch (MarketDataException ex) when (ex.Code is "numeric_range" or "numeric_division")
            {
                // Reject extreme out-of-range trial candidate cleanly without aborting the fit.
            }
        }

        try
        {
            if (VolLinearAlgebra.TrySolve(mat, out var sol) && sol[2].CompareTo(Zero) > 0 &&
                VolLinearAlgebra.Abs(sol[1]).CompareTo(RhoMax * sol[2]) <= 0 &&
                sol[2].CompareTo(MaxSlopeB * sigma) <= 0)
            {
                var bVal = sol[2] / sigma;
                var rhoVal = sol[1] / sol[2];
                Consider(sol[0], bVal, rhoVal);
                // Unconstrained optimum strictly inside feasible cone -> optimal for this (m, sigma).
                if (best.Params.B == bVal && best.Params.Rho == rhoVal && best.Params.A == sol[0])
                    return best;
            }
        }
        catch (MarketDataException ex) when (ex.Code is "numeric_range" or "numeric_division")
        {
            // Fall through to exact active-boundary 2x2 WLS solvers.
        }

        // Check active skew boundaries rho = +RhoMax and rho = -RhoMax via exact 2x2 WLS.
        foreach (var boundRho in new[] { RhoMax, Zero - RhoMax })
        {
            var m2 = new LatticeDecimal[2][];
            m2[0] = new LatticeDecimal[3];
            m2[1] = new LatticeDecimal[3];
            for (var i = 0; i < n; i++)
            {
                var q = weights[i];
                var g = boundRho * ys[i] + zs[i];
                var w = ws[i];
                m2[0][0] += q;
                m2[0][1] += q * g;
                m2[0][2] += q * w;
                m2[1][0] += q * g;
                m2[1][1] += q * g * g;
                m2[1][2] += q * g * w;
            }
            try
            {
                if (VolLinearAlgebra.TrySolve(m2, out var x2) && x2[1].CompareTo(Zero) >= 0 &&
                    x2[1].CompareTo(MaxSlopeB * sigma) <= 0)
                    Consider(x2[0], x2[1] / sigma, boundRho);
            }
            catch (MarketDataException ex) when (ex.Code is "numeric_range" or "numeric_division")
            {
                // Ignore overflowing boundary solve; flat fallback remains valid.
            }
        }

        return best;
    }

    private LatticeDecimal VolSse(SmileParameters p, LatticeDecimal[] ks, LatticeDecimal[] vols, LatticeDecimal t)
    {
        var sum = Zero;
        for (var i = 0; i < ks.Length; i++)
        {
            var diff = vols[i] - Evaluate(p, ks[i], t);
            sum += diff * diff;
        }
        return sum;
    }

    private static LatticeDecimal RequireYearFraction(LatticeDecimal? yearFraction) =>
        yearFraction is { } t && t.CompareTo(Zero) > 0
            ? t
            : throw new MarketDataException("vol_surface_input", "Raw SVI smile fitting and evaluation require a positive year fraction to expiry.");

    private static LatticeDecimal Clamp(LatticeDecimal value, LatticeDecimal lo, LatticeDecimal hi) =>
        value.CompareTo(lo) < 0 ? lo : value.CompareTo(hi) > 0 ? hi : value;
}
