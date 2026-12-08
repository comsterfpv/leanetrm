using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Crude;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.Api;

// Closed transport shapes. Native admission separately proves the sources and
// every allocation; neither this normalizer nor a preview digest authorizes money.
public static class CrudeParcelCostSources
{
    public const int MaximumRequestBytes = 256 * 1024;
    public const int MaximumWireBytes = 16 * 1024 * 1024;
    public static bool IsCommand(string? kind) => kind is "adopt_acquisition" or "adopt_freight" or "revise_freight" or "record_determination" or "retain_statement";

    public static JsonElement Normalize(JsonElement body)
    {
        var kind = Text(body, "kind", 64);
        string[] common = ["kind", "parcelId", "planId", "expectedHeadId", "sourceVersion", "evidence"];
        string[] fields = kind switch
        {
            "adopt_acquisition" => [.. common, "previousEvidenceId", "sourceKind", "invoiceId", "goodsCoverage"],
            "adopt_freight" => [.. common, "coverage", "currencyCatalogId", "currencyRevisionId", "currencyCode", "claims"],
            "revise_freight" => [.. common, "claimId", "previousRevisionId", "currencyCatalogId", "currencyRevisionId", "currencyCode",
                "state", "amount", "cause", "reason", "documentKey", "documentRevision", "lineKey", "documentDate"],
            "record_determination" => common,
            "retain_statement" => ["kind", "parcelId", "determinationId", "evidence"],
            _ => throw CrudeParcelCostCommands.Invalid()
        };
        Keys(body, fields);
        var result = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            if (field == "claims") continue;
            if (field == "amount")
            {
                ExactDecimal amount;
                try { amount = ExactDecimal.Parse(Text(body, field, 128)); }
                catch (MarketDataException) { throw CrudeParcelCostCommands.Invalid(); }
                if (amount.CompareTo(default(ExactDecimal)) < 0) throw CrudeParcelCostCommands.Invalid();
                result[field] = amount.ToString();
            }
            else if (field == "documentDate")
            {
                var raw = body.GetProperty(field);
                if (raw.ValueKind == JsonValueKind.Null) result[field] = null;
                else
                {
                    var text = Text(body, field, 10);
                    if (text.Length != 10 || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
                        parsed < new DateOnly(1, 1, 1) || parsed > new DateOnly(9999, 12, 30))
                        throw CrudeParcelCostCommands.Invalid();
                    result[field] = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
            }
            else if (field.EndsWith("Id", StringComparison.Ordinal))
            {
                var nullable = (field == "expectedHeadId" && kind != "revise_freight") || field is "previousEvidenceId" or "invoiceId";
                result[field] = Id(body, field, nullable);
            }
            else result[field] = Text(body, field, field is "evidence" or "reason" ? 500 : 128);
        }
        if (kind != "retain_statement")
        {
            var version = (string)result["sourceVersion"]!;
            if (version.Length != 64 || version.Any(c => !char.IsAsciiHexDigit(c))) throw CrudeParcelCostCommands.Invalid();
            result["sourceVersion"] = version.ToLowerInvariant();
        }
        if (kind == "adopt_acquisition")
        {
            if ((string)result["goodsCoverage"]! != "goods_only_v1" ||
                (string)result["sourceKind"]! is not ("receipt" or "invoice") ||
                ((string)result["sourceKind"]! == "invoice") != (result["invoiceId"] is not null))
                throw CrudeParcelCostCommands.Invalid();
        }
        if (kind == "adopt_freight")
        {
            var coverage = (string)result["coverage"]!;
            var claims = body.GetProperty("claims");
            if (claims.ValueKind != JsonValueKind.Array || claims.GetArrayLength() > CrudeParcelCosts.MaximumFreightClaims ||
                coverage is not ("no_freight" or "selected_claims") ||
                (coverage == "selected_claims") != (claims.GetArrayLength() > 0)) throw CrudeParcelCostCommands.Invalid();
            var normalized = claims.EnumerateArray().Select(Claim).OrderBy(c => (Guid)c["claimId"]!).ToArray();
            if (normalized.Select(c => c["claimId"]).Distinct().Count() != normalized.Length) throw CrudeParcelCostCommands.Invalid();
            result["claims"] = normalized;
        }
        if (kind == "revise_freight")
        {
            var state = (string)result["state"]!;
            var cause = (string)result["cause"]!;
            if (state is not ("estimate" or "actual") ||
                (state == "estimate" && cause != "estimate_revision") ||
                (state == "actual" && (cause is not ("actualization" or "actual_correction") || result["documentDate"] is null)))
                throw CrudeParcelCostCommands.Invalid();
        }
        return JsonSerializer.SerializeToElement(result);
    }

    private static Dictionary<string, object?> Claim(JsonElement body)
    {
        string[] fields = ["claimId", "claimKey", "supplierId", "supplierRevision", "supplierRole", "serviceKey", "serviceFrom", "serviceTo",
            "scope", "state", "amount", "documentKey", "documentRevision", "lineKey", "liabilityEvidence", "evidence"];
        Keys(body, fields);
        var result = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            if (field.EndsWith("Id", StringComparison.Ordinal)) result[field] = Id(body, field, false);
            else if (field == "supplierRevision")
            {
                if (body.GetProperty(field).ValueKind != JsonValueKind.Number ||
                    !body.GetProperty(field).TryGetInt32(out var revision) || revision < 1) throw CrudeParcelCostCommands.Invalid();
                result[field] = revision;
            }
            else if (field == "amount")
            {
                var amount = ExactDecimal.Parse(Text(body, field, 128));
                if (amount.CompareTo(default(ExactDecimal)) < 0) throw CrudeParcelCostCommands.Invalid();
                result[field] = amount.ToString();
            }
            else result[field] = Text(body, field, field.EndsWith("Evidence", StringComparison.Ordinal) || field == "evidence" ? 500 : 128);
        }
        if ((string)result["supplierRole"]! != "service_vendor" || (string)result["scope"]! != "incurred_inbound_owner_v1" ||
            (string)result["state"]! is not ("estimate" or "actual")) throw CrudeParcelCostCommands.Invalid();
        var from = TradingInstant.Parse((string)result["serviceFrom"]!, "crude_cost_input");
        var to = TradingInstant.Parse((string)result["serviceTo"]!, "crude_cost_input");
        if (from >= to) throw CrudeParcelCostCommands.Invalid();
        result["serviceFrom"] = from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        result["serviceTo"] = to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        return result;
    }

    private static void Keys(JsonElement body, string[] fields)
    {
        if (body.ValueKind != JsonValueKind.Object) throw CrudeParcelCostCommands.Invalid();
        var properties = body.EnumerateObject().ToArray();
        if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct().Count() != fields.Length ||
            properties.Any(p => !fields.Contains(p.Name))) throw CrudeParcelCostCommands.Invalid();
    }
    private static string Text(JsonElement body, string name, int maximum)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not {} text || text.Contains('\0') || text.Trim().Length is 0 || text.Trim().Length > maximum)
            throw CrudeParcelCostCommands.Invalid();
        return text.Trim();
    }
    private static Guid? Id(JsonElement body, string name, bool nullable)
    {
        if (nullable && body.GetProperty(name).ValueKind == JsonValueKind.Null) return null;
        if (!Guid.TryParse(Text(body, name, 36), out var id) || id == Guid.Empty) throw CrudeParcelCostCommands.Invalid();
        return id;
    }

    private static (CrudeParcelCostPolicy policy, CrudeParcelCostManifest manifest, ReferenceKey currency) ReadManifest(JsonElement input)
    {
        var currency = Key(input.GetProperty("currency"));
        var quantity = Key(input.GetProperty("quantitySpecification"));
        var policy = new CrudeParcelCostPolicy(input.Text("implementation"), currency, quantity,
            input.GetProperty("decimalPlaces").GetInt32(), CashTieRule.ToEven);
        if (input.Text("rounding") != "ties_to_even") throw CrudeParcelCostCommands.Invalid();
        var dispatches = input.GetProperty("dispatches").EnumerateArray().Select(d => new CrudeParcelCostDispatch(
            d.GetProperty("dispatchId").GetGuid(), d.GetProperty("saleTradeId").GetGuid(), d.GetProperty("saleRevision").GetInt32(),
            d.GetProperty("ordinal").GetInt32(), new(ExactDecimal.Parse(d.Text("quantity")), quantity))).ToImmutableArray();
        return (policy, new(new(ExactDecimal.Parse(input.Text("receiptQuantity")), quantity),
            new(ExactDecimal.Parse(input.Text("reservedQuantity")), quantity), dispatches), currency);
    }

    private static CrudeParcelCostComponent ReadComponent(JsonElement c, ReferenceKey currency) =>
        new(c.GetProperty("componentId").GetGuid(), c.GetProperty("revisionId").GetGuid(),
            c.TryGetProperty("predecessorId", out var pred) && pred.ValueKind != JsonValueKind.Null ? pred.GetGuid() : null,
            c.Text("kind") switch { "acquisition" => CrudeParcelCostKind.Acquisition,
                "freight" => CrudeParcelCostKind.Freight, _ => throw CrudeParcelCostCommands.Invalid() },
            c.Text("state") switch { "missing" => CrudeParcelCostState.Missing, "estimate" => CrudeParcelCostState.Estimate,
                "actual" => CrudeParcelCostState.Actual, _ => throw CrudeParcelCostCommands.Invalid() },
            c.GetProperty("amount").ValueKind == JsonValueKind.Null ? null : new Money(ExactDecimal.Parse(c.Text("amount")), currency));

    public static JsonElement Assess(JsonElement input)
    {
        var (policy, manifest, currency) = ReadManifest(input);
        var components = input.GetProperty("components").EnumerateArray().Select(c => ReadComponent(c, currency)).ToImmutableArray();
        var coverage = input.Text("freightCoverage") switch { "unselected" => CrudeFreightCoverage.Unselected,
            "no_freight" => CrudeFreightCoverage.NoFreight, "selected_claims" => CrudeFreightCoverage.SelectedClaims, _ => throw CrudeParcelCostCommands.Invalid() };
        var assessed = CrudeParcelCosts.Assess(policy, manifest, coverage, components);
        return JsonSerializer.SerializeToElement(new
        {
            complete = assessed.Complete, reasons = assessed.IncompleteReasons,
            ownedQuantity = assessed.OwnedQuantity.Amount.ToString(), availableQuantity = assessed.AvailableQuantity.Amount.ToString(),
            total = assessed.Total?.Amount.ToString(), remainingCost = assessed.RemainingCost?.Amount.ToString(),
            components = assessed.Components.Select(c => new { componentId = c.Component.ComponentId, revisionId = c.Component.RevisionId,
                amount = c.Component.Amount?.Amount.ToString(), remainingCost = c.RemainingCost?.Amount.ToString(),
                dispatchCosts = c.DispatchCosts.Select(m => m.Amount.ToString()) }),
            dispatches = assessed.Dispatches.Select(d => new { dispatchId = d.DispatchId, saleTradeId = d.SaleTradeId,
                saleRevision = d.SaleRevision, ordinal = d.Ordinal, cost = d.Cost?.Amount.ToString() })
        });
    }

    public static JsonElement CorrectFreight(JsonElement input)
    {
        var (policy, manifest, currency) = ReadManifest(input);
        var correction = input.GetProperty("freightCorrection");
        var previous = ReadComponent(correction.GetProperty("previous"), currency);
        var replacement = ReadComponent(correction.GetProperty("replacement"), currency);
        var bridge = CrudeParcelCosts.ExplainFreightCorrection(policy, manifest, previous, replacement);
        return JsonSerializer.SerializeToElement(new
        {
            componentId = bridge.ComponentId,
            previousRevisionId = bridge.PreviousRevisionId,
            revisionId = bridge.RevisionId,
            previousAmount = bridge.PreviousAmount.Amount.ToString(),
            amount = bridge.ReplacementAmount.Amount.ToString(),
            total = bridge.Total.Amount.ToString(),
            previousRemainingCost = bridge.PreviousRemainingCost.Amount.ToString(),
            remainingCost = bridge.ReplacementRemainingCost.Amount.ToString(),
            remainingCostDelta = bridge.RemainingCostDelta.Amount.ToString(),
            dispatches = bridge.Dispatches.Select(d => new
            {
                dispatchId = d.DispatchId,
                saleTradeId = d.SaleTradeId,
                saleRevision = d.SaleRevision,
                ordinal = d.Ordinal,
                previousCost = d.PreviousCost.Amount.ToString(),
                cost = d.ReplacementCost.Amount.ToString(),
                delta = d.Delta.Amount.ToString()
            })
        });
    }

    public static T Bounded<T>(T value)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web).Length > MaximumWireBytes)
            throw new MarketDataException("crude_cost_limit", "The complete cost response exceeds its 16 MiB limit.");
        return value;
    }
    private static ReferenceKey Key(JsonElement key) => new(new(key.GetProperty("catalogId").GetGuid(), key.GetProperty("revisionId").GetGuid()), key.Text("code"));
}
