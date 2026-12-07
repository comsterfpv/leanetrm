using System.Collections.Immutable;
using OpenEtrm.MarketData.Risk;

namespace OpenEtrm.MarketData.Trading;

/// <summary>
/// Immutable contractual unit cashflow Side representing 1 unit of <see cref="PaymentCurrency"/>
/// settled on <see cref="ValueDate"/> (<see cref="ValueTimingKind.UtcPaymentDay"/>).
/// Composed by cross-currency instruments such as FX forwards and FX swaps.
/// </summary>
[EconomicDefinition("currency_cash_side_v1")]
public sealed record CurrencyCashSide : ValueSide
{
    public const string ModelVersion = "currency_cash_side_pv_v1";

    [IdentityField] public ReferenceKey PaymentCurrency => Currency;
    [IdentityField] public DateOnly ValueDate { get; }
    [IdentityField] public bool NativeDiscounted { get; }

    public DateTimeOffset PaymentAt => new(ValueDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    public SidePaymentKey Payment => new(Id, 0, PaymentAt, Currency) { Timing = ValueTimingKind.UtcPaymentDay };

    public CurrencyCashSide(ReferenceKey currency, DateOnly valueDate, bool nativeDiscounted)
        : this(CanonicalId(currency, valueDate, nativeDiscounted), currency, valueDate, nativeDiscounted) { }

    public CurrencyCashSide(Guid id, ReferenceKey currency, DateOnly valueDate, bool nativeDiscounted)
        : base(
            id,
            currency,
            new(ExactDecimal.Parse("1"), currency),
            ModelVersion,
            [new(0, ComponentKind.Payment, null, null,
                new(valueDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                new(id, 0, new(valueDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), currency) { Timing = ValueTimingKind.UtcPaymentDay },
                null)])
    {
        if (valueDate.Year is < 1901 or > 2199)
            throw new MarketDataException("fx_instrument_definition", "A currency cash Side requires a valid contractual value date.");
        ValueDate = valueDate;
        NativeDiscounted = nativeDiscounted;
    }

    public static Guid CanonicalId(ReferenceKey currency, DateOnly valueDate, bool nativeDiscounted)
    {
        Money.RequireKey(currency);
        if (valueDate.Year is < 1901 or > 2199)
            throw new MarketDataException("fx_instrument_definition", "A currency cash Side requires a valid contractual value date.");
        return ContractIdentity.FromCanonical(
            $"currency_cash_side_v1:{currency.Revision.CatalogId:D}:{currency.Revision.RevisionId:D}:{currency.Code}:{valueDate:yyyy-MM-dd}:{(nativeDiscounted ? "discounted" : "undiscounted")}");
    }

    internal void RequireUndue(DateTimeOffset valuationAt)
    {
        if (PaymentDatePolicy.IsOverdue(PaymentAt, valuationAt))
            throw new MarketDataException("fx_delivery_due",
                $"FX settlement value date {ValueDate:yyyy-MM-dd} is past the valuation date; explicit FX settlement lifecycle is required.");
    }

    protected override ImmutableArray<ScheduleRowValue> Evaluate(SideValuationContext context, IReadOnlyList<ScheduleRow> rows)
    {
        var scope = context.UnitEvaluation;
        RequireUndue(scope.CalculationAt);
        var amount = ExactMoney.Parse("1", Currency);
        if (!NativeDiscounted)
            return [Value(rows[0], amount, amount, PaymentAt)];
        var factors = context.Inputs.Discounts([Payment]);
        if (factors.IsDefault || factors.Length != 1 || factors[0] is null || factors[0].Payment != Payment)
            throw new MarketDataException("fx_discount_missing", "Currency cash Side requires its exact declared discount factor.");
        var factor = factors[0];
        var pv = amount.Scale(factor.DiscountFactor);
        return [Value(rows[0], amount, pv, PaymentAt, discount: factor)];
    }
}
