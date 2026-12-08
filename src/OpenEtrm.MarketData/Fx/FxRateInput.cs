using System.Collections.Immutable;
using OpenEtrm.MarketData.Trading;

namespace OpenEtrm.MarketData.Fx;

public enum FxRateKind
{
    Spot = 1,
    Forward = 2
}

/// <summary>
/// Scenario-fenced FX market input declared on <see cref="Risk.UnitPricingContract.FxInputs"/>.
/// Carries structural value equality over its ordered explicit path legs.
/// </summary>
public sealed record FxRateInput(
    Guid TableId,
    int TableRevision,
    string TableCode,
    ReferenceKey FromCurrency,
    ReferenceKey ToCurrency,
    FxRateKind RateKind,
    DateOnly? ValueDate,
    ImmutableArray<FxTableLeg> Path)
{
    public void Validate()
    {
        if (TableId == Guid.Empty || TableRevision < 1 ||
            string.IsNullOrWhiteSpace(TableCode) || TableCode.Length > 64 || TableCode.Trim() != TableCode ||
            !Enum.IsDefined(RateKind) || Path.IsDefault)
            throw new MarketDataException("fx_rate_input", "Supply an exact FX table identity, rate kind and explicit path legs.");
        Money.RequireKey(FromCurrency);
        Money.RequireKey(ToCurrency);
        if (FromCurrency.Revision != ToCurrency.Revision)
            throw new MarketDataException("fx_rate_input", "FX conversion currencies must share one exact reference revision.");
        if (RateKind == FxRateKind.Spot && ValueDate is not null)
            throw new MarketDataException("fx_rate_input", "A spot FX input cannot declare a forward value date.");
        if (RateKind == FxRateKind.Forward && (ValueDate is null || ValueDate.Value.Year is < 1901 or > 2199))
            throw new MarketDataException("fx_rate_input", "A forward FX input requires an explicit contractual value date.");
        if (FromCurrency == ToCurrency)
        {
            if (!Path.IsEmpty)
                throw new MarketDataException("fx_path", "Same-currency FX input takes no path legs.");
            return;
        }
        if (Path.IsEmpty || Path.Length > 2 || Path.Any(l => l is null))
            throw new MarketDataException("fx_path", "Select one or two explicit ordered FX legs.");
        var current = FromCurrency;
        foreach (var leg in Path)
        {
            Money.RequireKey(leg.BaseCurrency);
            Money.RequireKey(leg.QuoteCurrency);
            if (leg.BaseCurrency.Revision != FromCurrency.Revision || leg.QuoteCurrency.Revision != FromCurrency.Revision)
                throw new MarketDataException("fx_path", "Every FX leg currency must belong to the same exact reference revision.");
            var legFrom = leg.Inverse ? leg.QuoteCurrency : leg.BaseCurrency;
            var legTo = leg.Inverse ? leg.BaseCurrency : leg.QuoteCurrency;
            if (legFrom != current)
                throw new MarketDataException("fx_path", $"FX leg '{leg.BaseCurrency.Code}/{leg.QuoteCurrency.Code}' does not connect from '{current.Code}'.");
            current = legTo;
        }
        if (current != ToCurrency)
            throw new MarketDataException("fx_path", $"Selected FX legs end in '{current.Code}' rather than '{ToCurrency.Code}'.");
    }

    public bool Equals(FxRateInput? other) =>
        other is not null &&
        TableId == other.TableId &&
        TableRevision == other.TableRevision &&
        string.Equals(TableCode, other.TableCode, StringComparison.Ordinal) &&
        FromCurrency == other.FromCurrency &&
        ToCurrency == other.ToCurrency &&
        RateKind == other.RateKind &&
        ValueDate == other.ValueDate &&
        ((Path.IsDefault && other.Path.IsDefault) || (!Path.IsDefault && !other.Path.IsDefault && Path.SequenceEqual(other.Path)));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(TableId);
        hash.Add(TableRevision);
        hash.Add(TableCode, StringComparer.Ordinal);
        hash.Add(FromCurrency);
        hash.Add(ToCurrency);
        hash.Add(RateKind);
        hash.Add(ValueDate);
        if (!Path.IsDefault)
        {
            hash.Add(Path.Length);
            foreach (var leg in Path) hash.Add(leg);
        }
        return hash.ToHashCode();
    }
}

/// <summary>
/// Operation-supplied immutable FX market table and explicit conversion paths for
/// valuing cross-currency instruments such as FX forwards and FX swaps.
/// </summary>
public sealed record FxValuationBinding(
    FxObservedTable Table,
    ImmutableDictionary<(ReferenceKey From, ReferenceKey To), ImmutableArray<FxTableLeg>> Paths)
{
    public ImmutableArray<FxTableLeg> RequirePath(ReferenceKey from, ReferenceKey to)
    {
        if (Table is null || Paths is null)
            throw new MarketDataException("fx_table_not_selected", "Supply an explicit FX table and conversion path binding.");
        if (from.Revision != Table.ReferenceRevision || to.Revision != Table.ReferenceRevision)
            throw new MarketDataException("fx_bundle", "FX instrument currencies must match the selected FX table's reference revision.");
        if (from == to) return [];
        if (!Paths.TryGetValue((from, to), out var legs) || legs.IsDefaultOrEmpty)
            throw new MarketDataException("fx_path", $"No explicit FX conversion path was supplied from '{from.Code}' to '{to.Code}' in FX table '{Table.Code}'.");
        return legs;
    }

    public static FxValuationBinding FromSinglePath(FxObservedTable table, ReferenceKey from, ReferenceKey to, ImmutableArray<FxTableLeg> legs)
    {
        if (table is null)
            throw new MarketDataException("fx_table_not_selected", "Supply an explicit FX table.");
        var dict = ImmutableDictionary.CreateBuilder<(ReferenceKey From, ReferenceKey To), ImmutableArray<FxTableLeg>>();
        if (from != to) dict.Add((from, to), legs);
        return new(table, dict.ToImmutable());
    }
}
