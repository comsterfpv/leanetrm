using OpenEtrm.MarketData.Options;

namespace OpenEtrm.MarketData.Iso.Ftr;

public enum IsoFtrVolatilityInputMode
{
    PathNormalSpreadVol = 1,
    NodalNormalVolWithCorrelation = 2,
}

public sealed record BachelierSpreadCallInputs
{
    public LatticeDecimal ForwardSpread { get; }
    public LatticeDecimal SpreadNormalVolatility { get; }
    public LatticeDecimal Years { get; }
    public LatticeDecimal Discount { get; }

    private BachelierSpreadCallInputs(
        LatticeDecimal forwardSpread,
        LatticeDecimal spreadNormalVolatility,
        LatticeDecimal years,
        LatticeDecimal discount)
    {
        ForwardSpread = forwardSpread;
        SpreadNormalVolatility = spreadNormalVolatility;
        Years = years;
        Discount = discount;
    }

    public static BachelierSpreadCallInputs FromPathSpreadVol(
        LatticeDecimal forwardSpread,
        LatticeDecimal spreadNormalVolatility,
        LatticeDecimal years,
        LatticeDecimal discount)
    {
        var zero = LatticeDecimal.Parse("0");
        if (spreadNormalVolatility.CompareTo(zero) < 0 || years.CompareTo(zero) < 0 || discount.CompareTo(zero) <= 0)
            throw new MarketDataException("bachelier_inputs",
                "Bachelier spread call requires nonnegative normal spread volatility, nonnegative time to expiry, and a positive discount factor.");
        return new(forwardSpread, spreadNormalVolatility, years, discount);
    }

    public static BachelierSpreadCallInputs FromNodalVols(
        LatticeDecimal forwardSpread,
        LatticeDecimal sinkNormalVolatility,
        LatticeDecimal sourceNormalVolatility,
        LatticeDecimal correlation,
        LatticeDecimal years,
        LatticeDecimal discount)
    {
        var zero = LatticeDecimal.Parse("0");
        var one = LatticeDecimal.Parse("1");
        var minusOne = LatticeDecimal.Parse("-1");
        if (sinkNormalVolatility.CompareTo(zero) < 0 || sourceNormalVolatility.CompareTo(zero) < 0 ||
            correlation.CompareTo(minusOne) < 0 || correlation.CompareTo(one) > 0 ||
            years.CompareTo(zero) < 0 || discount.CompareTo(zero) <= 0)
            throw new MarketDataException("bachelier_inputs",
                "Nodal Bachelier spread call requires nonnegative sink/source normal volatilities, correlation in [-1, 1], nonnegative time to expiry, and a positive discount factor.");

        // (σ_sink - ρ·σ_src)^2 + σ_src^2·(1 - ρ^2) = σ_sink^2 + σ_src^2 - 2ρ·σ_sink·σ_src,
        // factored as a sum of squares so fixed-point rounding can never produce a negative variance.
        var offset = sinkNormalVolatility - correlation * sourceNormalVolatility;
        var variance = offset * offset + sourceNormalVolatility * sourceNormalVolatility * (one - correlation * correlation);
        var spreadVol = variance.Sqrt();
        return new(forwardSpread, spreadVol, years, discount);
    }
}

public sealed record BachelierSpreadCallResult(
    LatticeDecimal UnitPrice,
    LatticeDecimal Delta,
    LatticeDecimal Gamma,
    LatticeDecimal Vega,
    LatticeDecimal TotalStdDev);

public static class BachelierSpreadCall
{
    public const string Implementation = "bachelier_spread_call_decimal_v1";

    public static LatticeDecimal UnitPrice(BachelierSpreadCallInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var totalStdDev = inputs.SpreadNormalVolatility * inputs.Years.Sqrt();
        return inputs.Discount * LatticeDecimal.BachelierCallUnitPrice(inputs.ForwardSpread, totalStdDev);
    }

    public static BachelierSpreadCallResult Evaluate(BachelierSpreadCallInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var sqrtT = inputs.Years.Sqrt();
        var totalStdDev = inputs.SpreadNormalVolatility * sqrtT;
        var (price, delta, gamma, vega) = LatticeDecimal.BachelierCallEvaluate(
            inputs.ForwardSpread, totalStdDev, sqrtT, inputs.Discount);
        return new(price, delta, gamma, vega, totalStdDev);
    }
}
