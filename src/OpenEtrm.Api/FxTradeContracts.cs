using System.Collections.Immutable;
using System.Text.Json.Serialization;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxValuationPathSelection(
    [property: JsonRequired] string FromCurrency,
    [property: JsonRequired] string ToCurrency,
    [property: JsonRequired] ImmutableArray<FxTableLegSelection> Legs);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxValuationSelection(
    [property: JsonRequired] Guid TableId,
    [property: JsonRequired] int Revision,
    [property: JsonRequired] ImmutableArray<FxValuationPathSelection> Paths);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxTradeTermsInput(
    [property: JsonRequired] string InstrumentKind,
    [property: JsonRequired] Guid ReferenceCatalogId,
    [property: JsonRequired] Guid ReferenceRevisionId,
    [property: JsonRequired] string BaseCurrency,
    [property: JsonRequired] string QuoteCurrency,
    [property: JsonRequired] string ValuationCurrency,
    [property: JsonRequired] string ValuationPolicy,
    [property: JsonRequired] string Direction,
    [property: JsonRequired] string BaseNotional,
    [property: JsonRequired] string NearValueDate,
    [property: JsonRequired] string NearRate,
    string? FarValueDate,
    string? FarRate,
    string? FarBaseNotional,
    string? FarBaseRatioNum,
    string? FarBaseRatioDen,
    [property: JsonRequired] bool Discounting);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxTradeCatalogRequest([property: JsonRequired] FuturesReadRequest Context);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxTradePreviewRequest(
    [property: JsonRequired] FuturesReadRequest Context,
    [property: JsonRequired] FxTradeTermsInput Terms,
    FxValuationSelection? FxValuation = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxTradeBookRequest(
    [property: JsonRequired] FuturesReadRequest Context,
    [property: JsonRequired] Guid OperationId,
    [property: JsonRequired] Guid TradeId,
    [property: JsonRequired] string OwnerId,
    [property: JsonRequired] Guid BookId,
    [property: JsonRequired] string TradeDate,
    [property: JsonRequired] Guid LegalEntityId,
    [property: JsonRequired] int LegalEntityRevision,
    [property: JsonRequired] Guid CounterpartyId,
    [property: JsonRequired] int CounterpartyRevision,
    [property: JsonRequired] FxTradeTermsInput Terms);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxTradeStatusRequest(
    [property: JsonRequired] FuturesReadRequest Context,
    [property: JsonRequired] string OwnerId,
    [property: JsonRequired] Guid OperationId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxTradeReadRequest(
    [property: JsonRequired] FuturesReadRequest Context,
    [property: JsonRequired] Guid TradeId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FxTradeValuationRequest(
    [property: JsonRequired] FuturesReadRequest Context,
    [property: JsonRequired] Guid TradeId,
    FxValuationSelection? FxValuation = null);

public sealed record FxTradeBookingReceipt(
    Guid OperationId,
    Guid TradeId,
    int Revision,
    Guid InstrumentId,
    Guid BindingId,
    string TradeReference,
    string InstrumentReference,
    bool Changed);

public sealed record FxTradeLegResult(
    int Slot,
    Guid SideId,
    string Role,
    string ValueDate,
    string Currency,
    string CurrencyLabel,
    string Coefficient,
    string NativeAmount,
    string NativePresentValue,
    string? DiscountFactor,
    string? FxFactor,
    string ValuationCurrency,
    string ValuationCurrencyLabel,
    string ValuationContribution);

public sealed record FxTradeValuationResult(
    string Measure,
    string MeasureLabel,
    string ValuationPolicy,
    ReferenceKey ValuationCurrency,
    string ValuationCurrencyLabel,
    string PresentValue,
    string PresentValueDisplay,
    string NumericalPolicy,
    Guid FxTableId,
    int FxTableRevision,
    string FxTableCode,
    string FxTableName,
    ImmutableArray<FxTradeLegResult> Legs);

public sealed record FxTradePreviewResult(
    Guid SnapshotId,
    Guid? ContextId,
    DateTimeOffset KnownAt,
    string Convention,
    string InstrumentKind,
    string BaseCurrency,
    string BaseCurrencyLabel,
    string QuoteCurrency,
    string QuoteCurrencyLabel,
    string ValuationCurrency,
    string ValuationCurrencyLabel,
    string ValuationPolicy,
    string Direction,
    string BaseNotional,
    string NearValueDate,
    string NearRate,
    string? FarValueDate,
    string? FarRate,
    string? FarBaseNotional,
    bool Discounting,
    FxTradeValuationResult Valuation,
    ImmutableArray<string> Limitations);
