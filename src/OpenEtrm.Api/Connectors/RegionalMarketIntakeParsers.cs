using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Connectors;
using OpenEtrm.MarketData.Power;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.Api.Connectors;

public sealed record RegionalPowerIntervalRow(
    string VenueCode,
    string BiddingZone,
    DateOnly DeliveryDate,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc,
    ExactDecimal Price,
    string CurrencyCode,
    string PriceUnitCode,
    ExactDecimal QuoteMultiplier);

public sealed record RegionalPowerDaySummary(
    DateOnly DeliveryDate,
    int IntervalMinutes,
    int IntervalCount,
    int OperatingHours,
    string DayKind,
    string BaseloadPrice,
    string? PeakloadPrice,
    int PeakloadIntervalCount,
    string CurrencyCode,
    string PriceUnitCode,
    string QuoteMultiplier);

public sealed record ParsedRegionalPowerBatch(
    ImmutableArray<RegionalPowerIntervalRow> Rows,
    ImmutableArray<RegionalPowerDaySummary> DaySummaries,
    ImmutableArray<IntervalSeriesSegmentInput> Segments,
    string DocumentSha256);

/// <summary>
/// Clean-room bounded UTF-8 CSV/JSON parsers for Canadian (AECO) and European (UK NBP,
/// Dutch TTF, EEX power futures, EPEX SPOT 60m/15m) market-data intake.
/// Enforces explicit positive quote multipliers, refuses bare ambiguous "therm" units,
/// and validates exact captured-IANA 23h/24h/25h DST completeness for regional power intervals.
/// Grants no exchange or market-operator redistribution rights.
/// </summary>
public static class RegionalMarketIntakeParsers
{
    public const int MaxFileBytes = 1_048_576;
    public const int MaxSettlementRows = 500;
    public const int MaxPowerIntervalRows = 5_000;

    private static readonly ExactDecimal One = ExactDecimal.Parse("1");
    private static readonly ExactDecimal SubUnitHundredth = ExactDecimal.Parse("0.01");

    private static readonly HashSet<string> AllowedSettlementFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "exchange_code",
        "product_code",
        "contract_code",
        "maturity_period",
        "instrument_kind",
        "option_right",
        "strike_price",
        "business_date",
        "observed_at_utc",
        "role",
        "publication_state",
        "revision_number",
        "price",
        "currency_code",
        "quote_unit_code",
        "quote_multiplier",
        "volume",
        "open_interest",
    };

    private static readonly HashSet<string> AllowedPowerIntervalFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "venue_code",
        "bidding_zone",
        "delivery_date",
        "starts_at_utc",
        "ends_at_utc",
        "price",
        "currency_code",
        "price_unit_code",
        "quote_multiplier",
    };

    private static readonly JsonDocumentOptions StrictJsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };

    /// <summary>
    /// Resolves explicit currency and positive quote multiplier without silent defaults.
    /// Explicitly pairs venue minor-unit codes "GBp"/"GBX" with ("GBP", 0.01) only;
    /// any contradictory multiplier (e.g., GBp with 1) is refused.
    /// </summary>
    public static (string CurrencyCode, ExactDecimal QuoteMultiplier) ResolveQuoteCurrencyAndMultiplier(
        string rawCurrency,
        ExactDecimal? explicitMultiplier,
        bool requireExplicitMultiplier,
        string errorCode)
    {
        if (string.IsNullOrWhiteSpace(rawCurrency) || rawCurrency.Trim() != rawCurrency)
            throw new MarketDataException(errorCode, "Supply an explicit currency code without leading or trailing spaces.");

        if (rawCurrency is "GBp" or "GBX")
        {
            if (requireExplicitMultiplier && explicitMultiplier is null)
                throw new MarketDataException(errorCode, "Minor-unit GBP pence quote requires explicit quoteMultiplier '0.01'.");
            if (explicitMultiplier is { } m && m.CompareTo(SubUnitHundredth) != 0)
                throw new MarketDataException(errorCode, $"Currency '{rawCurrency}' denotes GBP pence (0.01) and conflicts with quoteMultiplier '{m}'.");
            return ("GBP", SubUnitHundredth);
        }

        if (!ConnectorValidation.IsIsoCurrency(rawCurrency))
            throw new MarketDataException(errorCode, $"Unsupported currency code '{rawCurrency}'. Use an uppercase ISO-4217 currency code or explicit GBp/GBX with 0.01.");

        if (explicitMultiplier is null)
        {
            if (requireExplicitMultiplier)
                throw new MarketDataException(errorCode, "Supply an explicit positive quoteMultiplier on every record.");
            return (rawCurrency, One);
        }

        if (explicitMultiplier.Value.CompareTo(default) <= 0)
            throw new MarketDataException(errorCode, "Quote multiplier must be strictly positive.");

        return (rawCurrency, explicitMultiplier.Value);
    }

    public static void RejectAmbiguousTherm(string unitCode, string errorCode)
    {
        if (string.Equals(unitCode.Trim(), "therm", StringComparison.OrdinalIgnoreCase))
            throw new MarketDataException(errorCode, "Ambiguous bare 'therm' unit is refused; specify exact 'therm_ec', 'therm_us' or 'therm_it'.");
    }

    public static SettlementPriceBatch ParseRetainedSettlementsCsv(
        Guid requestId,
        string providerCode,
        string connectorId,
        string fileName,
        string rawPayload,
        int maximumRecords = MaxSettlementRows)
    {
        if (requestId == Guid.Empty)
            throw new MarketDataException("exchange_intake_input", "Supply a non-empty requestId.");
        if (!ConnectorValidation.IsCode(providerCode) || !ConnectorValidation.IsCode(connectorId))
            throw new MarketDataException("exchange_intake_input", "Supply valid providerCode and connectorId codes.");

        var started = ConnectorValidation.UtcNowMicros();
        var (safeFile, sourceUri, bytes, sha256) = ConnectorHttpGuard.ValidateRetainedDocument(fileName, rawPayload);
        var receivedAt = ConnectorValidation.UtcNowMicros();
        var normalized = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

        var rows = ParseCsvRecords(normalized, maximumRecords, AllowedSettlementFields, "connector_response");
        if (rows.Length == 0)
            throw new MarketDataException("connector_response", "Settlement CSV file must contain at least one settlement record.");

        var prices = ImmutableArray.CreateBuilder<CapturedSettlementPrice>(rows.Length);
        foreach (var row in rows)
        {
            var exchange = RequireField(row, "exchange_code", "connector_response");
            var product = RequireField(row, "product_code", "connector_response");
            var contract = RequireField(row, "contract_code", "connector_response");
            var maturity = RequireField(row, "maturity_period", "connector_response");
            var kind = ParseEnum<ExecutionInstrumentKind>(RequireField(row, "instrument_kind", "connector_response"), "connector_response");
            ExecutionOptionRight? right = OptionalField(row, "option_right") is { } rt ? ParseEnum<ExecutionOptionRight>(rt, "connector_response") : null;
            ExactDecimal? strike = OptionalField(row, "strike_price") is { } st ? ParseDecimal(st, "connector_response") : null;

            if (!DateOnly.TryParseExact(RequireField(row, "business_date", "connector_response"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var bizDate))
                throw new MarketDataException("connector_response", "Settlement business_date must be yyyy-MM-dd.");
            DateTimeOffset? observedAtUtc = OptionalField(row, "observed_at_utc") is { } obsText
                ? ConnectorValidation.ParseStrictUtc(obsText, "connector_response")
                : null;
            var role = ParseEnum<ObservationRole>(RequireField(row, "role", "connector_response"), "connector_response");
            var state = ParseEnum<PublicationState>(RequireField(row, "publication_state", "connector_response"), "connector_response");
            var revText = RequireField(row, "revision_number", "connector_response");
            if (revText.Length == 0 || revText[0] == '0' || !int.TryParse(revText, NumberStyles.None, CultureInfo.InvariantCulture, out var rev) || rev < 1)
                throw new MarketDataException("connector_response", "Settlement revision_number must be a positive integer.");

            var price = ParseDecimal(RequireField(row, "price", "connector_response"), "connector_response");
            var rawCurrency = RequireField(row, "currency_code", "connector_response");
            var unit = RequireField(row, "quote_unit_code", "connector_response");
            RejectAmbiguousTherm(unit, "connector_response");
            var rawMult = ParseDecimal(RequireField(row, "quote_multiplier", "connector_response"), "connector_response");
            var (currency, multiplier) = ResolveQuoteCurrencyAndMultiplier(rawCurrency, rawMult, requireExplicitMultiplier: true, "connector_response");
            ExactDecimal? volume = OptionalField(row, "volume") is { } vt ? ParseDecimal(vt, "connector_response") : null;
            ExactDecimal? oi = OptionalField(row, "open_interest") is { } oit ? ParseDecimal(oit, "connector_response") : null;

            prices.Add(new(providerCode, exchange, product, contract, maturity, kind, right, strike,
                bizDate, observedAtUtc, role, state, rev, price, currency, unit, multiplier, volume, oi, sha256));
        }

        var built = prices.ToImmutable();
        var completed = ConnectorValidation.UtcNowMicros();
        var doc = new ConnectorEvidenceDocument(sourceUri, receivedAt, sha256, "text/csv", "operator_retained_file", bytes.Length);
        var inputSha = ConnectorValidation.CanonicalJsonSha256(new
        {
            requestId,
            providerCode,
            connectorId,
            fileName = safeFile,
            format = "csv",
            documentSha256 = sha256,
            maximumRecords
        });
        var outputSha = ExchangeSettlementFeedClient.ComputeSettlementsOutputSha(built);
        var receipt = new ConnectorBatchReceipt(
            ConnectorBatchReceipt.IntakeSchema, connectorId, providerCode,
            ConnectorProvenanceKind.OperatorRetainedFile, requestId, started, completed, inputSha, outputSha, [doc], tradingEnabled: false);
        return new(receipt, built);
    }

    public static ParsedRegionalPowerBatch ParseRegionalPowerIntervalFile(
        string format,
        string content,
        PowerClock seriesClock,
        int expectedMinutes,
        string expectedCurrencyCode,
        string expectedCurrencyDisplay,
        string expectedUnitCode,
        string expectedUnitSymbol,
        ExactDecimal expectedQuoteMultiplier)
    {
        if (expectedMinutes is not (15 or 60))
            throw new MarketDataException("regional_power_interval", "Regional power interval intake supports 15-minute and 60-minute series resolutions.");

        var (normalized, sha) = ValidatePayload(content, "regional_power_file");
        var records = format switch
        {
            "csv" => ParseCsvRecords(normalized, MaxPowerIntervalRows, AllowedPowerIntervalFields, "regional_power_file"),
            "json" => ParseJsonObjectArray(normalized, MaxPowerIntervalRows, AllowedPowerIntervalFields, "regional_power_file"),
            _ => throw new MarketDataException("regional_power_file", "Choose 'csv' or 'json' as the regional power import format.")
        };
        if (records.Length == 0)
            throw new MarketDataException("regional_power_file", "The regional power file must contain at least one interval row.");

        var expectedDuration = TimeSpan.FromMinutes(expectedMinutes);
        var rows = ImmutableArray.CreateBuilder<RegionalPowerIntervalRow>(records.Length);
        var seenStarts = new HashSet<DateTimeOffset>();

        foreach (var rec in records)
        {
            var venue = RequireField(rec, "venue_code", "regional_power_file");
            var zone = RequireField(rec, "bidding_zone", "regional_power_file");
            if (!ConnectorValidation.IsCode(venue) || !ConnectorValidation.IsCode(zone))
                throw new MarketDataException("regional_power_file", "Supply valid venue_code and bidding_zone identifiers.");

            if (!DateOnly.TryParseExact(RequireField(rec, "delivery_date", "regional_power_file"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var deliveryDate))
                throw new MarketDataException("regional_power_file", "Each row requires delivery_date in yyyy-MM-dd format.");

            var start = ConnectorValidation.ParseStrictUtc(RequireField(rec, "starts_at_utc", "regional_power_file"), "regional_power_file");
            var end = ConnectorValidation.ParseStrictUtc(RequireField(rec, "ends_at_utc", "regional_power_file"), "regional_power_file");
            if (end - start != expectedDuration)
                throw new MarketDataException("regional_power_interval", $"Each interval must span exactly {expectedMinutes} minutes.");
            if (!seenStarts.Add(start))
                throw new MarketDataException("regional_power_duplicate", "The regional power file contains duplicate interval start timestamps.");

            var localOperatingDate = seriesClock.OperatingDate(start);
            if (localOperatingDate != deliveryDate)
                throw new MarketDataException("regional_power_dst_mismatch",
                    $"Interval {ConnectorValidation.FormatUtc(start)} falls on operating date {localOperatingDate:yyyy-MM-dd} in the series clock, not declared delivery_date {deliveryDate:yyyy-MM-dd}.");

            var price = ParseDecimal(RequireField(rec, "price", "regional_power_file"), "regional_power_file");
            var rawCcy = RequireField(rec, "currency_code", "regional_power_file");
            var unitCode = RequireField(rec, "price_unit_code", "regional_power_file");
            RejectAmbiguousTherm(unitCode, "regional_power_unit");
            var rawMult = ParseDecimal(RequireField(rec, "quote_multiplier", "regional_power_file"), "regional_power_file");
            var (ccy, mult) = ResolveQuoteCurrencyAndMultiplier(rawCcy, rawMult, requireExplicitMultiplier: true, "regional_power_unit");

            if (!string.Equals(ccy, expectedCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ccy, expectedCurrencyDisplay, StringComparison.OrdinalIgnoreCase))
                throw new MarketDataException("regional_power_currency",
                    $"Row currency '{ccy}' does not match the target interval series currency '{expectedCurrencyDisplay}'.");
            if (!UnitMatches(unitCode, expectedUnitCode, expectedUnitSymbol) || mult.CompareTo(expectedQuoteMultiplier) != 0)
                throw new MarketDataException("regional_power_unit",
                    $"Row quote unit '{unitCode}' × '{mult}' does not match the target interval series unit '{expectedUnitSymbol}' × '{expectedQuoteMultiplier}'.");

            rows.Add(new(venue, zone, deliveryDate, start, end, price, ccy, unitCode, mult));
        }

        var ordered = rows.OrderBy(r => r.StartsAtUtc).ToImmutableArray();
        var firstVenue = ordered[0].VenueCode;
        var firstZone = ordered[0].BiddingZone;
        if (ordered.Any(r => !string.Equals(r.VenueCode, firstVenue, StringComparison.Ordinal) ||
                             !string.Equals(r.BiddingZone, firstZone, StringComparison.Ordinal)))
            throw new MarketDataException("regional_power_scope", "All rows in one regional power import must belong to a single venue_code and bidding_zone.");
        var summaries = ImmutableArray.CreateBuilder<RegionalPowerDaySummary>();
        foreach (var dayGroup in ordered.GroupBy(r => r.DeliveryDate).OrderBy(g => g.Key))
        {
            var day = dayGroup.Key;
            var dayStart = seriesClock.StartOfDay(day).ToUniversalTime();
            var dayEnd = seriesClock.StartOfDay(day.AddDays(1)).ToUniversalTime();
            var dayMinutes = (int)(dayEnd - dayStart).TotalMinutes;
            if (dayMinutes % expectedMinutes != 0)
                throw new MarketDataException("regional_power_dst_incomplete", $"Operating day {day:yyyy-MM-dd} length ({dayMinutes}m) is not divisible by {expectedMinutes}m.");
            var expectedCount = dayMinutes / expectedMinutes;
            var dayRows = dayGroup.OrderBy(r => r.StartsAtUtc).ToArray();
            if (dayRows.Length != expectedCount)
                throw new MarketDataException("regional_power_dst_incomplete",
                    $"Operating day {day:yyyy-MM-dd} requires exactly {expectedCount} intervals ({dayMinutes / 60}h at {expectedMinutes}m) under the captured IANA clock, but received {dayRows.Length}.");

            var cursor = dayStart;
            var baseSum = SignedRatio.Zero;
            var peakSum = SignedRatio.Zero;
            var peakCount = 0;
            foreach (var r in dayRows)
            {
                if (r.StartsAtUtc != cursor || r.EndsAtUtc != cursor + expectedDuration)
                    throw new MarketDataException("regional_power_dst_incomplete",
                        $"Operating day {day:yyyy-MM-dd} has a gap or misaligned interval at {ConnectorValidation.FormatUtc(cursor)}.");
                cursor = r.EndsAtUtc;
                if (!SignedRatio.TryParse(r.Price.ToString(), out var rat))
                    throw new MarketDataException("regional_power_file", $"Invalid decimal price '{r.Price}'.");
                baseSum += rat;
                var local = seriesClock.LocalAt(r.StartsAtUtc);
                if (local.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday && local.Hour is >= 8 and < 20)
                {
                    peakSum += rat;
                    peakCount++;
                }
            }

            var operatingHours = dayMinutes / 60;
            var dayKind = operatingHours switch
            {
                23 => "dst_spring_forward_23h",
                25 => "dst_fall_back_25h",
                24 => "standard_24h",
                _ => $"custom_{operatingHours}h"
            };
            var baseMean = baseSum * new SignedRatio(1, expectedCount);
            string? peakMean = peakCount > 0 ? HalfEven18.Report(peakSum * new SignedRatio(1, peakCount)) : null;
            var first = dayRows[0];
            summaries.Add(new(
                day, expectedMinutes, expectedCount, operatingHours, dayKind,
                HalfEven18.Report(baseMean), peakMean, peakCount,
                first.CurrencyCode, first.PriceUnitCode, first.QuoteMultiplier.ToString()));
        }

        // Pack ordered intervals into contiguous segments for IntervalSeriesStore.Revise.
        var segments = ImmutableArray.CreateBuilder<IntervalSeriesSegmentInput>();
        var segStart = ordered[0].StartsAtUtc;
        var segExpectedNext = ordered[0].EndsAtUtc;
        var segValues = new List<string?> { ordered[0].Price.ToString() };
        for (var i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].StartsAtUtc == segExpectedNext)
            {
                segValues.Add(ordered[i].Price.ToString());
                segExpectedNext = ordered[i].EndsAtUtc;
            }
            else
            {
                segments.Add(new(ConnectorValidation.FormatUtc(segStart), [.. segValues]));
                segStart = ordered[i].StartsAtUtc;
                segExpectedNext = ordered[i].EndsAtUtc;
                segValues = [ordered[i].Price.ToString()];
            }
        }
        segments.Add(new(ConnectorValidation.FormatUtc(segStart), [.. segValues]));

        return new(ordered, summaries.ToImmutable(), segments.ToImmutable(), sha);
    }

    private static bool UnitMatches(string rawUnit, string expectedCode, string expectedSymbol)
    {
        var lower = rawUnit.Trim().ToLowerInvariant();
        if (lower == "therm") return false;
        var code = expectedCode.Trim().ToLowerInvariant();
        var sym = expectedSymbol.Trim().ToLowerInvariant();
        if (lower == code || lower == sym) return true;
        return (code, lower) switch
        {
            ("megawatt_hour", "mwh") => true,
            ("mmbtu_it", "mmbtu") => true,
            ("gigajoule", "gj") => true,
            ("gj", "gigajoule") => true,
            ("petroleum_barrel", "bbl") => true,
            _ => false
        };
    }

    private static (string Normalized, string Sha256) ValidatePayload(string content, string errorCode)
    {
        if (string.IsNullOrEmpty(content))
            throw new MarketDataException(errorCode, "Upload a non-empty UTF-8 CSV or JSON payload.");
        var bytes = Encoding.UTF8.GetBytes(content);
        if (bytes.Length > MaxFileBytes)
            throw new MarketDataException(errorCode, $"Import payload exceeds the {MaxFileBytes:N0}-byte limit.");
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        return (normalized, sha);
    }

    private static ImmutableArray<Dictionary<string, string>> ParseCsvRecords(
        string content,
        int maxRows,
        HashSet<string> allowedHeaders,
        string errorCode)
    {
        var rows = ParseCsvMatrix(content, errorCode);
        if (rows.Count < 2)
            throw new MarketDataException(errorCode, "CSV payload requires a header row and at least one data row.");
        var headers = rows[0].Select(h => h.Trim()).ToArray();
        if (headers.Length == 0 || headers.Any(string.IsNullOrEmpty))
            throw new MarketDataException(errorCode, "CSV header contains an empty column name.");
        var seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in headers)
        {
            if (!seenHeaders.Add(h))
                throw new MarketDataException(errorCode, $"CSV header contains duplicate column '{h}'.");
            if (!allowedHeaders.Contains(h))
                throw new MarketDataException(errorCode, $"Unrecognized CSV column '{h}'.");
        }

        var result = ImmutableArray.CreateBuilder<Dictionary<string, string>>();
        for (var i = 1; i < rows.Count; i++)
        {
            var cells = rows[i];
            if (cells.Count == 1 && string.IsNullOrWhiteSpace(cells[0])) continue;
            if (cells.Count != headers.Length)
                throw new MarketDataException(errorCode, $"CSV row {i + 1} has {cells.Count} columns; expected {headers.Length}.");
            if (result.Count >= maxRows)
                throw new MarketDataException(errorCode, $"CSV file exceeds the {maxRows:N0}-row limit.");
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var c = 0; c < headers.Length; c++)
                dict[headers[c]] = cells[c].Trim();
            result.Add(dict);
        }
        return result.ToImmutable();
    }

    private static List<List<string>> ParseCsvMatrix(string content, string errorCode)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        var closedQuote = false;
        for (var i = 0; i < content.Length; i++)
        {
            var ch = content[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"') { cell.Append('"'); i++; }
                    else { inQuotes = false; closedQuote = true; }
                }
                else cell.Append(ch);
            }
            else if (ch == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
                closedQuote = false;
            }
            else if (ch == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                closedQuote = false;
                rows.Add(row);
                row = [];
            }
            else if (closedQuote)
            {
                throw new MarketDataException(errorCode, "Malformed quoted CSV field.");
            }
            else if (ch == '"')
            {
                if (cell.Length != 0)
                    throw new MarketDataException(errorCode, "Malformed quoted CSV field.");
                inQuotes = true;
            }
            else cell.Append(ch);
        }
        if (inQuotes)
            throw new MarketDataException(errorCode, "Unterminated quoted field in CSV payload.");
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }
        return rows;
    }

    private static ImmutableArray<Dictionary<string, string>> ParseJsonObjectArray(
        string content,
        int maxRows,
        HashSet<string> allowedFields,
        string errorCode)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(content, StrictJsonOptions); }
        catch (JsonException) { throw new MarketDataException(errorCode, "Malformed JSON import payload."); }
        using (doc)
        {
            JsonElement arr;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arr = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                JsonElement? found = null;
                foreach (var top in doc.RootElement.EnumerateObject())
                {
                    if (!string.Equals(top.Name, "intervals", StringComparison.Ordinal) || found is not null)
                        throw new MarketDataException(errorCode, "JSON wrapper object may contain only a single 'intervals' array property.");
                    if (top.Value.ValueKind != JsonValueKind.Array)
                        throw new MarketDataException(errorCode, "JSON 'intervals' property must be an array.");
                    found = top.Value;
                }
                if (found is null)
                    throw new MarketDataException(errorCode, "JSON payload must be an array of objects or an object containing an 'intervals' array.");
                arr = found.Value;
            }
            else
            {
                throw new MarketDataException(errorCode, "JSON payload must be an array of objects or an object containing an 'intervals' array.");
            }
            var result = ImmutableArray.CreateBuilder<Dictionary<string, string>>();
            foreach (var elem in arr.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    throw new MarketDataException(errorCode, "Each JSON array element must be an object.");
                if (result.Count >= maxRows)
                    throw new MarketDataException(errorCode, $"JSON file exceeds the {maxRows:N0}-row limit.");
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in elem.EnumerateObject())
                {
                    if (!allowedFields.Contains(prop.Name))
                        throw new MarketDataException(errorCode, $"Unrecognized JSON property '{prop.Name}'.");
                    if (!dict.TryAdd(prop.Name, prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString()!.Trim(),
                        JsonValueKind.Number => prop.Value.GetRawText(),
                        JsonValueKind.Null => "",
                        _ => throw new MarketDataException(errorCode, $"Unsupported JSON value type for '{prop.Name}'.")
                    }))
                        throw new MarketDataException(errorCode, $"Duplicate JSON property '{prop.Name}'.");
                }
                result.Add(dict);
            }
            return result.ToImmutable();
        }
    }

    private static string RequireField(Dictionary<string, string> rec, string key, string errorCode) =>
        rec.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : throw new MarketDataException(errorCode, $"Missing required field '{key}'.");

    private static string? OptionalField(Dictionary<string, string> rec, string key) =>
        rec.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;

    private static ExactDecimal ParseDecimal(string text, string errorCode)
    {
        try { return ExactDecimal.Parse(text); }
        catch (MarketDataException) { throw new MarketDataException(errorCode, $"Invalid exact decimal value '{text}'."); }
    }

    private static TEnum ParseEnum<TEnum>(string text, string errorCode) where TEnum : struct, Enum =>
        text.Length > 0 && char.IsAsciiLetter(text[0]) && Enum.TryParse<TEnum>(text, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new MarketDataException(errorCode, $"Unsupported value '{text}' for {typeof(TEnum).Name}.");
}
