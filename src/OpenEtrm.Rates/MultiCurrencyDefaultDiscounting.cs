using System.Collections.Immutable;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Trading;

namespace OpenEtrm.Rates;

/// <summary>
/// Composes one immutable <see cref="CurrencyDefaultDiscounting"/> per currency so a
/// multi-currency instrument (such as an FX forward or FX swap) discounts each leg in
/// its own currency's default rate curve and preserves independent currency Rate Rho.
/// Safe for concurrent reads across sibling risk scenarios.
/// </summary>
public sealed class MultiCurrencyDefaultDiscounting : ISideDiscounting
{
    public MarketSnapshot Snapshot { get; }
    public bool Discounting { get; }
    public ImmutableDictionary<SidePaymentKey, PaymentDiscount> Inputs { get; }
    private readonly ImmutableDictionary<ReferenceKey, CurrencyDefaultDiscounting> byCurrency;

    public MultiCurrencyDefaultDiscounting(
        ImmutableArray<SidePaymentKey> payments,
        MarketSnapshot snapshot,
        bool discounting,
        IReadOnlyDictionary<ReferenceKey, CurrencyDiscountCurve?> currencyDefaults)
    {
        if (payments.IsDefault || snapshot is null || currencyDefaults is null)
            throw new MarketDataException("discount_context", "Explicit side payment keys, snapshot and per-currency discount defaults are required.");
        if (payments.Distinct().Count() != payments.Length)
            throw new MarketDataException("side_payment_factors", "Side payment identities must be distinct in this discount context.");
        foreach (var payment in payments) payment.RequireUndue(snapshot);
        Snapshot = snapshot;
        Discounting = discounting;
        var builder = ImmutableDictionary.CreateBuilder<ReferenceKey, CurrencyDefaultDiscounting>();
        var inputs = ImmutableDictionary.CreateBuilder<SidePaymentKey, PaymentDiscount>();
        foreach (var group in payments.GroupBy(p => p.Currency))
        {
            var keys = group.ToImmutableArray();
            CurrencyDiscountCurve? curve = null;
            if (discounting)
                currencyDefaults.TryGetValue(group.Key, out curve);
            var provider = new CurrencyDefaultDiscounting(keys, snapshot, discounting, curve);
            builder.Add(group.Key, provider);
            foreach (var entry in provider.Inputs) inputs.Add(entry.Key, entry.Value);
        }
        byCurrency = builder.ToImmutable();
        Inputs = inputs.ToImmutable();
    }

    public ImmutableArray<SidePaymentFactor> Resolve(ImmutableArray<SidePaymentKey> payments, MarketSnapshot snapshot) =>
        Dispatch(payments, snapshot, (provider, group) => provider.Resolve(group, snapshot));

    public ImmutableArray<SidePaymentFactor> ResolveForValuation(
        ImmutableArray<SidePaymentKey> payments,
        MarketSnapshot source,
        DateTimeOffset calculationAt,
        string? clockPolicy) =>
        Dispatch(payments, source, (provider, group) => provider.ResolveForValuation(group, source, calculationAt, clockPolicy));

    private ImmutableArray<SidePaymentFactor> Dispatch(
        ImmutableArray<SidePaymentKey> payments,
        MarketSnapshot snapshot,
        Func<CurrencyDefaultDiscounting, ImmutableArray<SidePaymentKey>, ImmutableArray<SidePaymentFactor>> resolve)
    {
        if (payments.IsDefault || payments.Distinct().Count() != payments.Length)
            throw new MarketDataException("side_payment_factors", "Supply distinct exact side payment keys.");
        if (payments.IsEmpty)
        {
            if (snapshot is null || !Snapshot.HasSameInputs(snapshot))
                throw new MarketDataException("side_context", "An exact matching valuation snapshot is required.");
            return [];
        }
        if (payments.Length == 1)
        {
            if (!byCurrency.TryGetValue(payments[0].Currency, out var single))
                throw new MarketDataException("discount_curve_missing", $"No prepared discount context exists for currency '{payments[0].Currency.Code}'.");
            return resolve(single, payments);
        }
        var results = new SidePaymentFactor[payments.Length];
        var index = new Dictionary<SidePaymentKey, int>(payments.Length);
        for (var i = 0; i < payments.Length; i++) index.Add(payments[i], i);
        foreach (var group in payments.GroupBy(p => p.Currency))
        {
            if (!byCurrency.TryGetValue(group.Key, out var provider))
                throw new MarketDataException("discount_curve_missing", $"No prepared discount context exists for currency '{group.Key.Code}'.");
            var resolved = resolve(provider, [.. group]);
            foreach (var factor in resolved) results[index[factor.Payment]] = factor;
        }
        return [.. results];
    }
}
