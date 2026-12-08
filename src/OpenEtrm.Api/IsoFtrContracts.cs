using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Iso;
using OpenEtrm.MarketData.Iso.Ftr;

namespace OpenEtrm.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveIsoAccountRequest(
    Guid RequestId,
    Guid? IsoReferenceCatalogId,
    Guid? IsoReferenceRevisionId,
    string IsoMarketCode,
    Guid LegalEntityId,
    int LegalEntityRevision,
    string ExternalAccountId,
    string DisplayName,
    string AccountRole,
    string EffectiveFrom,
    string? EffectiveTo = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveIsoAccountMappingRequest(
    Guid RequestId,
    Guid IsoAccountId,
    Guid BookId,
    Guid CounterpartyId,
    int CounterpartyRevision);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IsoFtrPeriodInput(
    string DeliveryFrom,
    string DeliveryTo,
    string PaymentAtUtc,
    string? SourceCurveCode = null,
    Guid? SourceContractId = null,
    string? SinkCurveCode = null,
    Guid? SinkContractId = null,
    string? PathCurveCode = null,
    Guid? PathContractId = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BookIsoFtrObligationRequest(
    Guid RequestId,
    Guid? SnapshotId,
    Guid? TradeId,
    Guid BookId,
    Guid? DefinitionRevisionId,
    Guid? IsoReferenceCatalogId,
    Guid? IsoReferenceRevisionId,
    string IsoMarketCode,
    Guid IsoAccountId,
    Guid SourceNodeId,
    Guid SinkNodeId,
    Guid TouClassId,
    string DeliveryFrom,
    string DeliveryTo,
    string ValuationPolicy,
    string? ActualRuleVersion,
    string BillingSchedulePolicy,
    string PriceUnitBasis,
    string AcquisitionPrice,
    string MwQuantity,
    string AcquisitionKind,
    string? EntitlementSettlementBasis,
    Guid? PinnedEntitlementTradeId,
    Guid? AuctionId,
    string? ExternalAwardId,
    string TradeDate,
    Guid LegalEntityId,
    int LegalEntityRevision,
    Guid CounterpartyId,
    int CounterpartyRevision,
    string? UpfrontPaymentAtUtc = null,
    int? PaymentLagDays = null,
    IsoFtrPeriodInput[]? Periods = null,
    string? Memo = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ImportIsoFtrAwardsRequest(
    Guid RequestId,
    string IsoMarketCode,
    Guid AuctionId,
    Guid? NetworkModelId,
    string ProvenanceKind,
    string? Format,
    string? ContentText,
    string? DocumentSha256,
    StagedIsoFtrAwardInput[]? Rows = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StagedIsoFtrAwardInput(
    string ExternalAwardId,
    string ExternalAccountId,
    string SourceNodeCode,
    string SinkNodeCode,
    string TouClassCode,
    string DeliveryFrom,
    string DeliveryTo,
    string MwQuantity,
    string ClearingPrice,
    string PriceUnitBasis,
    string BillingSchedulePolicy,
    string ValuationPolicy,
    string AcquisitionKind,
    string CurrencyCode);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BookStagedIsoFtrAwardsRequest(
    Guid RequestId,
    Guid? SnapshotId,
    Guid AccountMappingId,
    Guid? DefinitionRevisionId,
    string TradeDate,
    Guid[] StagedRowIds,
    string? ActualRuleVersion = null,
    string? UpfrontPaymentAtUtc = null,
    int? PaymentLagDays = null,
    IsoFtrPeriodInput[]? Periods = null,
    string? Memo = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IsoFtrFundingFactorInput(
    string HourStartUtc,
    string HourEndUtc,
    long FundingNumerator,
    long FundingDenominator,
    int RevisionNumber);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordIsoFtrFundingFactorsRequest(
    Guid RequestId,
    Guid? IsoReferenceCatalogId,
    Guid? IsoReferenceRevisionId,
    string IsoMarketCode,
    string ProvenanceKind,
    string DocumentSha256,
    IsoFtrFundingFactorInput[] Factors);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DetermineIsoFtrAccountHourFundingRequest(
    Guid RequestId,
    Guid IsoAccountId,
    string HourStartUtc,
    string? AttributionPolicy = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordIsoFtrExcessAllocationRequest(
    Guid RequestId,
    Guid IsoAccountId,
    string PeriodFrom,
    string PeriodTo,
    string AllocationKind,
    string Amount,
    string CurrencyCode,
    int RevisionNumber,
    string ProvenanceKind,
    string DocumentSha256);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordIsoFtrPaymentRequest(
    Guid RequestId,
    Guid TradeId,
    Guid BindingId,
    int InstallmentOrdinal,
    string PaymentReference,
    string DeterminedAtUtc,
    string PaidAtUtc,
    string Amount,
    string CurrencyCode);

public sealed record ParsedIsoFtrAwardBatch(
    ImmutableArray<StagedIsoFtrAwardInput> Rows,
    string DocumentSha256);

public static class IsoFtrAwardIntakeParser
{
    public const int MaxRawBytes = 1_048_576;
    public const int MaxRows = 5_000;

    private static readonly HashSet<string> AllowedColumns = new(StringComparer.Ordinal)
    {
        "external_award_id",
        "external_account_id",
        "source_node_code",
        "sink_node_code",
        "tou_class_code",
        "delivery_from",
        "delivery_to",
        "mw_quantity",
        "clearing_price",
        "price_unit_basis",
        "billing_schedule_policy",
        "valuation_policy",
        "acquisition_kind",
        "currency_code",
    };

    private static readonly Regex Sha256Regex = new(@"^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static ParsedIsoFtrAwardBatch ParseFile(string format, string contentText, string? expectedSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(format))
            throw new MarketDataException("iso_ftr_award_format", "Supply an explicit award file format (csv or json).");
        if (string.IsNullOrWhiteSpace(contentText))
            throw new MarketDataException("iso_ftr_award_empty", "Supply a non-empty retained FTR award file.");

        var bytes = Encoding.UTF8.GetBytes(contentText);
        if (bytes.Length > MaxRawBytes)
            throw new MarketDataException("iso_ftr_award_size", $"Retained FTR award file exceeds the {MaxRawBytes:N0}-byte limit.");

        var actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            if (!Sha256Regex.IsMatch(expectedSha256))
                throw new MarketDataException("iso_ftr_input", "Supply a 64-character lowercase SHA-256 document digest.");
            if (!string.Equals(actualSha, expectedSha256, StringComparison.Ordinal))
                throw new MarketDataException("iso_ftr_sha_mismatch", "Uploaded FTR award file digest does not match supplied documentSha256.");
        }

        var rows = format.ToLowerInvariant() switch
        {
            "csv" => ParseCsv(contentText),
            "json" => ParseJson(contentText),
            _ => throw new MarketDataException("iso_ftr_award_format", "Choose csv or json for retained FTR award files.")
        };
        if (rows.IsEmpty || rows.Length > MaxRows)
            throw new MarketDataException("iso_ftr_award_rows", $"Retained FTR award file must contain 1 to {MaxRows:N0} rows.");
        return new ParsedIsoFtrAwardBatch(rows, actualSha);
    }

    private static ImmutableArray<StagedIsoFtrAwardInput> ParseCsv(string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n')
            .Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        if (lines.Length < 2)
            throw new MarketDataException("iso_ftr_award_empty", "CSV award file must include a header row and at least one award row.");

        var header = ParseCsvLine(lines[0]).Select(h => h.Trim()).ToArray();
        if (header.Distinct(StringComparer.Ordinal).Count() != header.Length)
            throw new MarketDataException("iso_ftr_award_schema", "Duplicate CSV header column in FTR award file.");
        foreach (var col in header)
        {
            if (!AllowedColumns.Contains(col))
                throw new MarketDataException("iso_ftr_award_schema", $"Unsupported CSV column '{col}' in FTR award file.");
        }
        if (header.Length != AllowedColumns.Count)
            throw new MarketDataException("iso_ftr_award_schema", "CSV award file must supply all 14 required award columns.");

        var colIndex = header.Select((name, idx) => (name, idx)).ToDictionary(x => x.name, x => x.idx, StringComparer.Ordinal);
        var builder = ImmutableArray.CreateBuilder<StagedIsoFtrAwardInput>(lines.Length - 1);
        for (var i = 1; i < lines.Length; i++)
        {
            var cells = ParseCsvLine(lines[i]);
            if (cells.Count != header.Length)
                throw new MarketDataException("iso_ftr_award_schema", $"CSV row {i + 1} has {cells.Count} columns; expected {header.Length}.");
            string Cell(string name) => cells[colIndex[name]].Trim();
            builder.Add(ValidateRow(new StagedIsoFtrAwardInput(
                Cell("external_award_id"), Cell("external_account_id"),
                Cell("source_node_code"), Cell("sink_node_code"), Cell("tou_class_code"),
                Cell("delivery_from"), Cell("delivery_to"),
                Cell("mw_quantity"), Cell("clearing_price"),
                Cell("price_unit_basis"), Cell("billing_schedule_policy"),
                Cell("valuation_policy"), Cell("acquisition_kind"), Cell("currency_code")), i + 1));
        }
        return builder.ToImmutable();
    }

    private static ImmutableArray<StagedIsoFtrAwardInput> ParseJson(string content)
    {
        using var doc = ParseStrictJson(content);
        JsonElement rowsEl;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            rowsEl = doc.RootElement;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            var props = doc.RootElement.EnumerateObject().ToArray();
            if (props.Length != 1 || props[0].Name != "rows" || props[0].Value.ValueKind != JsonValueKind.Array)
                throw new MarketDataException("iso_ftr_award_schema", "JSON award file object root must contain only a 'rows' array.");
            rowsEl = props[0].Value;
        }
        else
        {
            throw new MarketDataException("iso_ftr_award_schema", "JSON award file must be an array or an object with a 'rows' array.");
        }

        var builder = ImmutableArray.CreateBuilder<StagedIsoFtrAwardInput>();
        var idx = 0;
        foreach (var item in rowsEl.EnumerateArray())
        {
            idx++;
            if (item.ValueKind != JsonValueKind.Object)
                throw new MarketDataException("iso_ftr_award_schema", $"JSON award row {idx} must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in item.EnumerateObject())
            {
                if (!AllowedColumns.Contains(p.Name))
                    throw new MarketDataException("iso_ftr_award_schema", $"Unsupported JSON field '{p.Name}' in FTR award row {idx}.");
                seen.Add(p.Name);
            }
            if (seen.Count != AllowedColumns.Count)
                throw new MarketDataException("iso_ftr_award_schema", $"JSON award row {idx} is missing required fields.");

            string Field(string name)
            {
                var v = item.GetProperty(name);
                return v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString()!.Trim(),
                    JsonValueKind.Number => v.GetRawText().Trim(),
                    _ => throw new MarketDataException("iso_ftr_award_schema", $"Field '{name}' in row {idx} must be a string or number.")
                };
            }
            builder.Add(ValidateRow(new StagedIsoFtrAwardInput(
                Field("external_award_id"), Field("external_account_id"),
                Field("source_node_code"), Field("sink_node_code"), Field("tou_class_code"),
                Field("delivery_from"), Field("delivery_to"),
                Field("mw_quantity"), Field("clearing_price"),
                Field("price_unit_basis"), Field("billing_schedule_policy"),
                Field("valuation_policy"), Field("acquisition_kind"), Field("currency_code")), idx));
        }
        return builder.ToImmutable();
    }

    public static StagedIsoFtrAwardInput ValidateRow(StagedIsoFtrAwardInput rawRow, int rowNumber)
    {
        ArgumentNullException.ThrowIfNull(rawRow);
        var row = new StagedIsoFtrAwardInput(
            rawRow.ExternalAwardId?.Trim() ?? "",
            rawRow.ExternalAccountId?.Trim() ?? "",
            rawRow.SourceNodeCode?.Trim() ?? "",
            rawRow.SinkNodeCode?.Trim() ?? "",
            rawRow.TouClassCode?.Trim() ?? "",
            rawRow.DeliveryFrom?.Trim() ?? "",
            rawRow.DeliveryTo?.Trim() ?? "",
            rawRow.MwQuantity?.Trim() ?? "",
            rawRow.ClearingPrice?.Trim() ?? "",
            rawRow.PriceUnitBasis?.Trim() ?? "",
            rawRow.BillingSchedulePolicy?.Trim() ?? "",
            rawRow.ValuationPolicy?.Trim() ?? "",
            rawRow.AcquisitionKind?.Trim() ?? "",
            rawRow.CurrencyCode?.Trim() ?? "");

        if (string.IsNullOrWhiteSpace(row.ExternalAwardId) || row.ExternalAwardId.Length > 80 ||
            string.IsNullOrWhiteSpace(row.ExternalAccountId) || row.ExternalAccountId.Length > 80 ||
            string.IsNullOrWhiteSpace(row.SourceNodeCode) || string.IsNullOrWhiteSpace(row.SinkNodeCode) ||
            string.Equals(row.SourceNodeCode, row.SinkNodeCode, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(row.TouClassCode) || string.IsNullOrWhiteSpace(row.CurrencyCode))
            throw new MarketDataException("iso_ftr_award_row", $"Award row {rowNumber} requires valid award ID, account, distinct source/sink nodes, TOU class, and currency.");

        if (!DateOnly.TryParseExact(row.DeliveryFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
            !DateOnly.TryParseExact(row.DeliveryTo, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to) ||
            to <= from)
            throw new MarketDataException("iso_ftr_award_row", $"Award row {rowNumber} requires ordered yyyy-MM-dd delivery dates.");

        var mw = ExactDecimal.Parse(row.MwQuantity);
        if (mw.CompareTo(default) <= 0)
            throw new MarketDataException("iso_ftr_primary_quantity", $"Award row {rowNumber} must specify strictly positive MW quantity.");

        var price = ExactDecimal.Parse(row.ClearingPrice);
        _ = IsoAuctionMarkNormalizer.ParsePriceUnitBasis(row.PriceUnitBasis);
        var bill = IsoFtrWire.ParseBillingSchedulePolicy(row.BillingSchedulePolicy);
        if (bill == IsoFtrBillingSchedulePolicy.SecondaryBilateral)
            throw new MarketDataException("iso_ftr_billing_schedule", $"Award row {rowNumber} cannot use secondary bilateral billing on an auction award.");
        _ = IsoFtrWire.ParseValuationPolicy(row.ValuationPolicy);
        var kind = IsoFtrWire.ParseAcquisitionKind(row.AcquisitionKind);
        if (kind == IsoFtrAcquisitionKind.SecondaryTransfer)
            throw new MarketDataException("iso_ftr_award_row", $"Award row {rowNumber} cannot stage a secondary transfer through auction award intake.");
        if (kind == IsoFtrAcquisitionKind.ArrSelfScheduleZeroCost && price != default)
            throw new MarketDataException("iso_ftr_arr_cost", $"Award row {rowNumber} ARR self-schedule requires zero clearing price.");

        return row;
    }

    private static JsonDocument ParseStrictJson(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        var keyStacks = new Stack<HashSet<string>>();
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                    keyStacks.Push(new HashSet<string>(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject)
                    keyStacks.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName && keyStacks.Count > 0)
                {
                    var name = reader.GetString()!;
                    if (!keyStacks.Peek().Add(name))
                        throw new MarketDataException("iso_ftr_award_schema", $"Duplicate JSON property '{name}' in FTR award file.");
                }
            }
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        }
        catch (JsonException ex)
        {
            throw new MarketDataException("iso_ftr_award_schema", $"Invalid JSON in FTR award file: {ex.Message}");
        }
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                    else inQuotes = false;
                }
                else current.Append(c);
            }
            else if (c == ',')
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else if (c == '"' && current.Length == 0) inQuotes = true;
            else current.Append(c);
        }
        if (inQuotes)
            throw new MarketDataException("iso_ftr_award_schema", "Unterminated quoted field in CSV award file.");
        result.Add(current.ToString());
        return result;
    }
}
