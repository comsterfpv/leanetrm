using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Npgsql;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Iso;
using OpenEtrm.MarketData.Iso.Ftr;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Commands;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.Api;

public sealed class IsoFtrStore(PreviewDatabase database)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SideCalendarPolicy NeutralCalendars = new(
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        CalendarBinding.NotApplicable(),
        SideCalendarPolicy.Implementation);

    internal static string Refusal(string code) => code switch
    {
        "iso_ftr_denied" => "This ISO FTR/CRR operation requires current authorization and an editable working context.",
        "iso_ftr_unavailable" => "One or more ISO FTR/CRR positions in this scope cannot be read under current authority.",
        "iso_ftr_request_conflict" => "This request identity was already used with different ISO FTR inputs. Retry the unchanged original request or use a new request identity.",
        "iso_ftr_account_conflict" => "A different ISO participant account already exists for this ISO market and account code.",
        "iso_ftr_mapping_conflict" => "A different account-to-book mapping already exists for this ISO account and book.",
        "iso_ftr_trade_conflict" => "A different ISO FTR obligation revision already exists for this trade identity.",
        "iso_ftr_award_conflict" => "A different award row already exists for this auction and external award reference.",
        "iso_ftr_award_already_booked" => "One or more selected award rows have already been booked.",
        "iso_ftr_funding_conflict" => "A conflicting hourly funding factor or account-hour determination already exists for this ISO market, operating hour, and revision.",
        "iso_ftr_excess_conflict" => "A different excess congestion allocation already exists for this ISO account, period, allocation kind and statement reference.",
        "iso_ftr_payment_conflict" => "A different payment record already exists for this trade, installment ordinal and reference.",
        "iso_ftr_market_missing" => "The selected ISO market contract does not exist in the pinned reference revision.",
        "iso_ftr_definition_missing" => "The selected sealed market-data definition revision is missing, unsealed, or does not match the ISO reference revision.",
        "iso_ftr_book_missing" => "The selected book is not visible in the active catalog.",
        "iso_ftr_account_missing" => "The selected ISO participant account was not found in the active catalog.",
        "iso_ftr_tou_missing" => "The selected ISO TOU class or published TOU product version was not found.",
        "iso_ftr_node_missing" => "The selected source or sink pricing node was not found in this ISO market.",
        "iso_ftr_auction_missing" => "The selected ISO auction was not found in the active catalog.",
        "iso_ftr_trade_missing" => "The requested ISO FTR obligation trade was not found.",
        "iso_ftr_award_missing" => "The selected staged award row was not found.",
        "iso_ftr_funding_factor_missing" => "The selected certified hourly funding factor was not found for this ISO market and operating hour.",
        "iso_ftr_target_mismatch" => "One or more FTR trade target rows do not match active primary holdings on this ISO participant account.",
        "iso_ftr_primary_quantity" => "Primary auction awards and ARR self-schedules require a positive MW quantity; book a reversed source/sink path for a counterflow position.",
        "iso_ftr_arr_cost" => "ARR self-schedules must carry zero acquisition price.",
        "iso_ftr_billing_schedule" => "Primary ISO auction awards and ARR self-schedules cannot use secondary bilateral billing.",
        "iso_ftr_settlement_basis" => "Secondary transfers require an explicit entitlement settlement basis.",
        "iso_ftr_passthrough_pin" => "ISO-funded passthrough secondary transfers must pin a visible primary FTR trade in the same ISO market.",
        "iso_ftr_path" => "Source and sink pricing nodes must be distinct.",
        "iso_ftr_curve" => "One or more curve-marked settlement periods reference a curve contract absent from the selected sealed definition revision.",
        "iso_ftr_auction_not_cleared" => "Award batches can only be staged for cleared or finalized auctions.",
        "iso_ftr_award_duplicate" => "An award batch cannot repeat the same external award reference.",
        "iso_ftr_mapping_mismatch" => "Each staged award row must be booked through a mapping belonging to its own ISO participant account.",
        "iso_ftr_award_booking_mismatch" => "The booked trade does not match the staged award's terms, book, or ISO participant account.",
        "iso_ftr_funding_ratio" => "Hourly funding ratios require exact rational fractions between 0 and 1 over a 1-hour interval.",
        "iso_ftr_payment_ordinal" => "The payment installment ordinal is outside this FTR acquisition schedule.",
        "iso_ftr_payment_direction" => "The payment sign does not match the contractual acquisition cashflow direction for this FTR.",
        "iso_ftr_payment_conservation" => "This payment exceeds the remaining unpaid acquisition balance for this installment, or the installment has zero contractual cash.",
        "iso_ftr_da_source_ambiguous" => "Multiple visible day-ahead hourly LMP sources match this pricing node.",
        "iso_ftr_mta_ambiguous" => "Multiple cleared mark-to-auction marks tie on clearing timestamp and round for this delivery period.",
        "iso_ftr_options_unsupported" => "The selected ISO market does not support FTR or CRR options.",
        "iso_ftr_option_arr_unsupported" => "ARR self-schedule zero-cost conversion applies only to FTR obligations, never FTR options.",
        "iso_ftr_option_settlement_policy" => "Choose a supported option settlement policy matching the selected ISO market.",
        "ercot_ptp_option_with_refund_unsupported" => "ERCOT PTP Option with Refund is not supported until a dedicated tariff-versioned policy is qualified.",
        "ercot_resource_node_option_derating_unsupported" => "ERCOT Resource-Node PTP Options cannot use the Hub/Load Zone policy; select the ERCOT §7.9.1.2 Resource-Node derated settlement policy.",
        "ercot_option_settlement_point" => "ERCOT Hub/Load Zone PTP Options require a Hub or Load Zone sink settlement point.",
        "ercot_rn_option_settlement_point" => "ERCOT §7.9.1.2 Resource-Node PTP Options require a Resource-Node sink settlement point (RN, PCCRN, LCCRN, or PUN).",
        "ercot_rn_option_determinants" => "Supply valid non-negative ERCOT §7.9.1.2 derating amount and hedge value billing determinants over exact 1-hour UTC intervals.",
        "ercot_rn_option_determinants_missing" => "ERCOT §7.9.1.2 Resource-Node PTP Option settlement requires certified hourly derating amount and hedge value billing determinants.",
        "iso_ftr_determinant_conflict" => "A different ERCOT billing determinant revision already exists for this path, operating hour, and revision number.",
        "iso_arr_quantity" => "ARR allocations require a strictly positive MW quantity.",
        "iso_arr_missing" => "The selected ARR allocation was not found in the active catalog.",
        "iso_arr_clearing_ambiguous" => "Both nodal and path clearing marks exist for this ARR linked auction; resolve the ambiguity explicitly.",
        "iso_arr_conversion_quantity" => "ARR self-schedule conversion requires a strictly positive MW quantity.",
        "iso_arr_over_conversion" => "ARR self-schedule conversion exceeds the remaining unconverted cash-settled ARR MW.",
        "iso_arr_conversion_terms" => "ARR self-schedule conversion must create a zero-cost ARR FTR obligation matching the ARR's exact path, TOU class, delivery window, account, and book.",
        "iso_ftr_bid_conflict" => "A different pre-auction bid portfolio already exists for this ISO account, auction, portfolio code, and revision.",
        _ => "The ISO FTR/CRR operation was refused by contract, data validation, or authority rules."
    };

    internal static object BuildBookCommandEnvelope(BookIsoFtrObligationRequest request) => new
    {
        snapshotId = request.SnapshotId,
        tradeId = request.TradeId,
        bookId = request.BookId,
        definitionRevisionId = request.DefinitionRevisionId,
        isoReferenceCatalogId = request.IsoReferenceCatalogId,
        isoReferenceRevisionId = request.IsoReferenceRevisionId,
        isoMarketCode = NullIfBlank(request.IsoMarketCode),
        isoAccountId = request.IsoAccountId,
        sourceNodeId = request.SourceNodeId,
        sinkNodeId = request.SinkNodeId,
        touClassId = request.TouClassId,
        deliveryFrom = NullIfBlank(request.DeliveryFrom),
        deliveryTo = NullIfBlank(request.DeliveryTo),
        valuationPolicy = NullIfBlank(request.ValuationPolicy),
        actualRuleVersion = NullIfBlank(request.ActualRuleVersion),
        billingSchedulePolicy = NullIfBlank(request.BillingSchedulePolicy),
        priceUnitBasis = NullIfBlank(request.PriceUnitBasis),
        acquisitionPrice = NullIfBlank(request.AcquisitionPrice),
        mwQuantity = NullIfBlank(request.MwQuantity),
        acquisitionKind = NullIfBlank(request.AcquisitionKind),
        entitlementSettlementBasis = NullIfBlank(request.EntitlementSettlementBasis),
        pinnedEntitlementTradeId = request.PinnedEntitlementTradeId,
        auctionId = request.AuctionId,
        externalAwardId = NullIfBlank(request.ExternalAwardId),
        tradeDate = NullIfBlank(request.TradeDate),
        legalEntityId = request.LegalEntityId,
        legalEntityRevision = request.LegalEntityRevision,
        counterpartyId = request.CounterpartyId,
        counterpartyRevision = request.CounterpartyRevision,
        upfrontPaymentAtUtc = NullIfBlank(request.UpfrontPaymentAtUtc),
        paymentLagDays = request.PaymentLagDays,
        periods = request.Periods?.Select(p => new
        {
            deliveryFrom = NullIfBlank(p.DeliveryFrom),
            deliveryTo = NullIfBlank(p.DeliveryTo),
            paymentAtUtc = NullIfBlank(p.PaymentAtUtc),
            sourceCurveCode = NullIfBlank(p.SourceCurveCode),
            sourceContractId = p.SourceContractId,
            sinkCurveCode = NullIfBlank(p.SinkCurveCode),
            sinkContractId = p.SinkContractId,
            pathCurveCode = NullIfBlank(p.PathCurveCode),
            pathContractId = p.PathContractId,
        }).ToArray(),
        memo = NullIfBlank(request.Memo),
    };

    internal static object BuildBookAwardsCommandEnvelope(BookStagedIsoFtrAwardsRequest request) => new
    {
        snapshotId = request.SnapshotId,
        accountMappingId = request.AccountMappingId,
        definitionRevisionId = request.DefinitionRevisionId,
        tradeDate = NullIfBlank(request.TradeDate),
        stagedRowIds = request.StagedRowIds,
        actualRuleVersion = NullIfBlank(request.ActualRuleVersion),
        upfrontPaymentAtUtc = NullIfBlank(request.UpfrontPaymentAtUtc),
        paymentLagDays = request.PaymentLagDays,
        periods = request.Periods?.Select(p => new
        {
            deliveryFrom = NullIfBlank(p.DeliveryFrom),
            deliveryTo = NullIfBlank(p.DeliveryTo),
            paymentAtUtc = NullIfBlank(p.PaymentAtUtc),
            sourceCurveCode = NullIfBlank(p.SourceCurveCode),
            sourceContractId = p.SourceContractId,
            sinkCurveCode = NullIfBlank(p.SinkCurveCode),
            sinkContractId = p.SinkContractId,
            pathCurveCode = NullIfBlank(p.PathCurveCode),
            pathContractId = p.PathContractId,
        }).ToArray(),
        memo = NullIfBlank(request.Memo),
    };

    public async Task<JsonElement?> CheckRequestReplay(
        NpgsqlConnection connection,
        string permission,
        Guid requestId,
        string expectedKind,
        object envelope,
        CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT security.iso_ftr_check_request($1,$2,$3,$4,$5::jsonb)::text", connection);
        cmd.Parameters.AddWithValue(database.Manifest.CatalogId);
        cmd.Parameters.AddWithValue(permission);
        cmd.Parameters.AddWithValue(requestId);
        cmd.Parameters.AddWithValue(expectedKind);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(envelope, Json));
        var raw = await cmd.ExecuteScalarAsync(ct);
        return raw is string text ? ParseJson(text) : null;
    }

    public async Task<object> ReadCatalog(
        NpgsqlConnection connection,
        Guid? refCatalogId,
        Guid? refRevisionId,
        string? isoMarketCode,
        PinnedContext? pin,
        CancellationToken ct)
    {
        var topoStore = new IsoTopologyStore(database);
        var topo = await topoStore.ReadTopology(connection, refCatalogId, refRevisionId, isoMarketCode, null, null, "", 200, 0, ct, pin: pin);
        var acctMap = await ReadAccountsAndMappings(connection, isoMarketCode, ct);

        var refCatId = topo.GetProperty("referenceCatalogId").GetGuid();
        var refRevId = topo.GetProperty("referenceRevisionId").GetGuid();
        Guid? defRevId = null;
        await using (var revCmd = new NpgsqlCommand("""
            SELECT r.id
            FROM market_data.revisions r
            WHERE r.catalog_id = $1
              AND r.reference_catalog_id = $2
              AND r.reference_revision_id = $3
              AND r.state = 'sealed'
            ORDER BY r.generation DESC, EXISTS (
                SELECT 1 FROM market_data.curves c
                WHERE c.catalog_id = r.catalog_id AND c.revision_id = r.id
            ) DESC, r.id DESC
            LIMIT 1
            """, connection))
        {
            revCmd.Parameters.AddWithValue(database.Manifest.CatalogId);
            revCmd.Parameters.AddWithValue(refCatId);
            revCmd.Parameters.AddWithValue(refRevId);
            if (await revCmd.ExecuteScalarAsync(ct) is Guid matchedRev)
                defRevId = matchedRev;
        }
        ImmutableArray<JsonElement> curves = defRevId is not { } resolvedDefRev
            ? []
            : await PreviewDatabase.Rows(connection, """
                SELECT jsonb_build_object(
                    'curveCode', c.code,
                    'contracts', coalesce((
                        SELECT jsonb_agg(jsonb_build_object(
                            'contractId', mc.id,
                            'deliveryFrom', to_char(mc.delivery_from, 'YYYY-MM-DD'),
                            'deliveryTo', to_char(mc.delivery_to, 'YYYY-MM-DD'))
                            ORDER BY mc.delivery_from)
                        FROM market_data.curve_members cm
                        JOIN market_data.contracts mc ON (mc.catalog_id, mc.revision_id, mc.id) = (cm.catalog_id, cm.revision_id, cm.contract_id)
                        WHERE (cm.catalog_id, cm.revision_id, cm.curve_code) = (c.catalog_id, c.revision_id, c.code)
                    ), '[]'::jsonb))::text
                FROM market_data.curves c
                WHERE c.catalog_id = $1 AND c.revision_id = $2
                ORDER BY c.code
                """, [database.Manifest.CatalogId, resolvedDefRev], ct);

        return new
        {
            definitionRevisionId = defRevId,
            referenceCatalogId = refCatId,
            referenceRevisionId = refRevId,
            isoMarkets = topo.GetProperty("markets"),
            touClasses = topo.GetProperty("touClasses"),
            networkModels = topo.GetProperty("networkModels"),
            nodes = topo.GetProperty("nodesPage").GetProperty("rows"),
            auctions = topo.GetProperty("auctions"),
            accounts = acctMap.GetProperty("accounts"),
            mappings = acctMap.GetProperty("mappings"),
            books = acctMap.GetProperty("books"),
            legalEntities = acctMap.GetProperty("legalEntities"),
            counterparties = acctMap.GetProperty("counterparties"),
            primaryEntitlementTrades = acctMap.GetProperty("primaryEntitlementTrades"),
            capabilities = acctMap.GetProperty("capabilities"),
            curves,
        };
    }

    public async Task<JsonElement> ReadAccountsAndMappings(NpgsqlConnection connection, string? isoMarketCode, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT security.iso_ftr_read_accounts_and_mappings($1,$2)::text", connection);
        cmd.Parameters.AddWithValue(database.Manifest.CatalogId);
        cmd.Parameters.AddWithValue((object?)NullIfBlank(isoMarketCode) ?? DBNull.Value);
        return ParseJson((string)(await cmd.ExecuteScalarAsync(ct))!);
    }

    public async Task<JsonElement> SaveAccount(NpgsqlConnection connection, SaveIsoAccountRequest request, CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        var (refCat, refRev) = ResolveWriteReference(request.IsoReferenceCatalogId, request.IsoReferenceRevisionId);
        var from = ParseDate(request.EffectiveFrom, "iso_ftr_input");
        DateOnly? to = string.IsNullOrWhiteSpace(request.EffectiveTo) ? null : ParseDate(request.EffectiveTo, "iso_ftr_input");
        if (to is not null && to <= from)
            throw new MarketDataException("iso_ftr_input", "Account effective end date must follow effective start date.");

        return await CallJson(connection, "security.iso_ftr_save_account", request.RequestId, new
        {
            isoReferenceCatalogId = refCat,
            isoReferenceRevisionId = refRev,
            isoMarketCode = request.IsoMarketCode?.Trim(),
            legalEntityId = request.LegalEntityId,
            legalEntityRevision = request.LegalEntityRevision,
            externalAccountId = request.ExternalAccountId?.Trim(),
            displayName = request.DisplayName?.Trim(),
            accountRole = request.AccountRole?.Trim(),
            effectiveFrom = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            effectiveTo = to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        }, ct);
    }

    public async Task<JsonElement> SaveAccountMapping(NpgsqlConnection connection, SaveIsoAccountMappingRequest request, CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        RequireGuid(request.IsoAccountId, "iso_ftr_input", "Supply a valid isoAccountId.");
        RequireGuid(request.BookId, "iso_ftr_input", "Supply a valid bookId.");
        RequireGuid(request.CounterpartyId, "iso_ftr_input", "Supply a valid counterpartyId.");
        if (request.CounterpartyRevision < 1)
            throw new MarketDataException("iso_ftr_input", "Supply a positive counterparty revision.");

        return await CallJson(connection, "security.iso_ftr_save_account_mapping", request.RequestId, new
        {
            isoAccountId = request.IsoAccountId,
            bookId = request.BookId,
            counterpartyId = request.CounterpartyId,
            counterpartyRevision = request.CounterpartyRevision,
        }, ct);
    }

    public async Task<JsonElement> BookObligation(
        NpgsqlConnection connection,
        BookIsoFtrObligationRequest request,
        DateTimeOffset executedAt,
        CancellationToken ct)
    {
        var payload = await BuildObligationBookingPayload(connection, request, ct);
        await using var cmd = new NpgsqlCommand("SELECT security.iso_ftr_book_obligation($1,$2,$3::jsonb,$4)::text", connection);
        cmd.Parameters.AddWithValue(database.Manifest.CatalogId);
        cmd.Parameters.AddWithValue(request.RequestId);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(payload, Json));
        cmd.Parameters.AddWithValue(executedAt.ToUniversalTime());
        return ParseJson((string)(await cmd.ExecuteScalarAsync(ct))!);
    }

    internal async Task<object> BuildObligationBookingPayload(
        NpgsqlConnection connection,
        BookIsoFtrObligationRequest request,
        CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        RequireGuid(request.BookId, "iso_ftr_input", "Supply a valid bookId.");
        RequireGuid(request.IsoAccountId, "iso_ftr_input", "Supply a valid isoAccountId.");
        RequireGuid(request.SourceNodeId, "iso_ftr_path", "Supply a valid sourceNodeId.");
        RequireGuid(request.SinkNodeId, "iso_ftr_path", "Supply a valid sinkNodeId.");
        RequireGuid(request.TouClassId, "iso_ftr_input", "Supply a valid touClassId.");
        if (request.SourceNodeId == request.SinkNodeId)
            throw new MarketDataException("iso_ftr_path", "FTR source and sink pricing nodes must be distinct.");
        if (request.DefinitionRevisionId is not { } defRevId || defRevId == Guid.Empty)
            throw new MarketDataException("iso_ftr_definition_missing", "Supply an explicit sealed market-data definition revision.");

        var (refCat, refRev) = ResolveWriteReference(request.IsoReferenceCatalogId, request.IsoReferenceRevisionId);
        var defRev = new DefinitionRevision(database.Manifest.CatalogId, defRevId);
        var from = ParseDate(request.DeliveryFrom, "iso_ftr_period");
        var to = ParseDate(request.DeliveryTo, "iso_ftr_period");
        var tradeDate = ParseDate(request.TradeDate, "iso_ftr_input");
        var isoCode = request.IsoMarketCode?.Trim() ?? "";
        var valPolicy = IsoFtrWire.ParseValuationPolicy(request.ValuationPolicy);
        var billPolicy = IsoFtrWire.ParseBillingSchedulePolicy(request.BillingSchedulePolicy);
        var unitBasis = IsoAuctionMarkNormalizer.ParsePriceUnitBasis(request.PriceUnitBasis);
        var acqKind = IsoFtrWire.ParseAcquisitionKind(request.AcquisitionKind);
        IsoFtrEntitlementSettlementBasis? settleBasis = string.IsNullOrWhiteSpace(request.EntitlementSettlementBasis)
            ? null
            : IsoFtrWire.ParseSettlementBasis(request.EntitlementSettlementBasis);
        var mwQty = ExactDecimal.Parse(request.MwQuantity);
        var acqPrice = ExactDecimal.Parse(request.AcquisitionPrice);

        var topoStore = new IsoTopologyStore(database);
        var (contract, clock, holidays) = await topoStore.LoadContractAndCalendar(connection, refCat, refRev, isoCode, from, to, ct);
        var (touClassCode, touMask) = await LoadTouClassMask(connection, refCat, refRev, isoCode, request.TouClassId, contract.DaSettlementMinutes, ct);
        var touGrid = IsoFtrTouGridTerm.From(clock, touMask, holidays);

        if (string.IsNullOrWhiteSpace(request.ActualRuleVersion))
            throw new MarketDataException("iso_ftr_actual_rule", "Supply an explicit interval actual release rule.");
        var actualRuleVersion = request.ActualRuleVersion.Trim();
        var actualRule = actualRuleVersion switch
        {
            IntervalActualRule.PjmDayAheadReplay => IsoFtrActualRuleTerm.PjmDayAheadReplay,
            IntervalActualRule.SupportedVersion => IsoFtrActualRuleTerm.IntervalEndDue,
            _ => throw new MarketDataException("iso_ftr_actual_rule", "Choose a supported interval actual rule.")
        };

        var needsLag = billPolicy is IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment or IsoFtrBillingSchedulePolicy.ProRataDailyInstallment
            || (valPolicy == IsoFtrValuationPolicy.MarkToAuctionNodal && request.Periods is not { Length: > 0 });
        if (request.PaymentLagDays is { } suppliedLag && suppliedLag is < 0 or > 90)
            throw new MarketDataException("iso_ftr_acquisition", "Settlement payment lag must be between 0 and 90 days.");
        if (needsLag && request.PaymentLagDays is null)
            throw new MarketDataException("iso_ftr_acquisition", "Supply an explicit settlement payment lag in days (0–90).");
        var lagDays = request.PaymentLagDays ?? 0;

        var (sinkPeriods, sourcePeriods, pathPeriods) = BuildSettlementPeriods(
            valPolicy, defRev, from, to, lagDays, request.Periods);

        var totalPerMwUnitPrice = IsoFtrAcquisitionSide.ConvertToTotalPerMwPrice(
            contract, acqPrice, unitBasis, from, to, clock, touMask, holidays);
        var installments = BuildInstallments(
            contract, billPolicy, from, to, clock, touMask, holidays, request.UpfrontPaymentAtUtc, lagDays);

        var acqSide = new IsoFtrAcquisitionSide(
            OperationIdentity.For("iso_ftr_acq_side_v1", request.RequestId),
            contract, billPolicy, unitBasis, totalPerMwUnitPrice, installments, NeutralCalendars, from, to);

        IsoTransmissionRightInstrument instrument;
        object[] sidePayloads;
        if (valPolicy == IsoFtrValuationPolicy.PathSpreadCurve)
        {
            var pathSide = new IsoPathCongestionSide(
                OperationIdentity.For("iso_ftr_path_side_v1", request.RequestId),
                contract, request.SourceNodeId, request.SinkNodeId,
                touClassCode, touGrid, clock, actualRule, pathPeriods, NeutralCalendars);
            instrument = IsoTransmissionRightInstrument.CreatePathSpread(
                OperationIdentity.For("iso_ftr_instrument_v1", request.RequestId), pathSide, acqSide);
            sidePayloads =
            [
                BuildPathSidePayload(pathSide),
                BuildAcqSidePayload(acqSide),
            ];
        }
        else
        {
            var sinkSide = new IsoNodeCongestionSide(
                OperationIdentity.For("iso_ftr_sink_side_v1", request.RequestId),
                contract, request.SinkNodeId, touClassCode, touGrid, clock,
                valPolicy, actualRule, sinkPeriods, NeutralCalendars);
            var sourceSide = new IsoNodeCongestionSide(
                OperationIdentity.For("iso_ftr_source_side_v1", request.RequestId),
                contract, request.SourceNodeId, touClassCode, touGrid, clock,
                valPolicy, actualRule, sourcePeriods, NeutralCalendars);
            instrument = IsoTransmissionRightInstrument.CreateNodal(
                OperationIdentity.For("iso_ftr_instrument_v1", request.RequestId), sinkSide, sourceSide, acqSide);
            sidePayloads =
            [
                BuildNodeSidePayload(sinkSide, "sink_congestion", 1),
                BuildNodeSidePayload(sourceSide, "source_congestion", -1),
                BuildAcqSidePayload(acqSide),
            ];
        }

        // Domain validation gate (reversed-path vs sold-entitlement, ARR zero-cost, passthrough pin, billing policy)
        instrument.ValidateTradeTerms(mwQty, acqKind, settleBasis, request.PinnedEntitlementTradeId);
        var instIdentity = instrument.EconomicIdentity;

        return new
        {
            commandEnvelope = BuildBookCommandEnvelope(request),
            tradeId = request.TradeId,
            bookId = request.BookId,
            definitionRevisionId = defRevId,
            isoReferenceCatalogId = refCat,
            isoReferenceRevisionId = refRev,
            isoMarketCode = isoCode,
            isoAccountId = request.IsoAccountId,
            sourceNodeId = request.SourceNodeId,
            sinkNodeId = request.SinkNodeId,
            touClassId = request.TouClassId,
            touClassCode,
            deliveryFrom = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            deliveryTo = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            valuationPolicy = IsoFtrWire.Wire(valPolicy),
            billingSchedulePolicy = IsoFtrWire.Wire(billPolicy),
            priceUnitBasis = IsoAuctionMarkNormalizer.Wire(unitBasis),
            acquisitionPrice = acqPrice.ToString(),
            totalPerMwPrice = totalPerMwUnitPrice.Value.ToString(),
            currencyCode = contract.Currency.Code,
            mwQuantity = mwQty.ToString(),
            acquisitionKind = IsoFtrWire.Wire(acqKind),
            entitlementSettlementBasis = settleBasis is null ? null : IsoFtrWire.Wire(settleBasis.Value),
            pinnedEntitlementTradeId = request.PinnedEntitlementTradeId,
            auctionId = request.AuctionId,
            externalAwardId = NullIfBlank(request.ExternalAwardId),
            tradeDate = tradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            legalEntityId = request.LegalEntityId,
            legalEntityRevision = request.LegalEntityRevision,
            counterpartyId = request.CounterpartyId,
            counterpartyRevision = request.CounterpartyRevision,
            memo = NullIfBlank(request.Memo),
            instrumentEconomicVersion = instIdentity.Version,
            instrumentEconomicCanonical = instIdentity.Canonical,
            instrumentTerms = new
            {
                actualRule = new { anchor = actualRule.Anchor, offsetMinutes = actualRule.OffsetMinutes, version = actualRule.Version },
                touClassCode,
                valuationPolicy = IsoFtrWire.Wire(valPolicy),
                billingSchedulePolicy = IsoFtrWire.Wire(billPolicy),
                priceUnitBasis = IsoAuctionMarkNormalizer.Wire(unitBasis),
            },
            sides = sidePayloads,
        };
    }

    public async Task<JsonElement> ImportAwardBatch(NpgsqlConnection connection, ImportIsoFtrAwardsRequest request, CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        RequireGuid(request.AuctionId, "iso_ftr_input", "Supply a valid auctionId.");
        var isoCode = request.IsoMarketCode?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(isoCode))
            throw new MarketDataException("iso_ftr_input", "Supply an explicit ISO market code.");

        ImmutableArray<StagedIsoFtrAwardInput> parsedRows;
        string docSha;
        if (!string.IsNullOrWhiteSpace(request.ContentText))
        {
            if (request.Rows is { Length: > 0 })
                throw new MarketDataException("iso_ftr_input", "Supply either a retained file or structured award rows, not both.");
            var parsed = IsoFtrAwardIntakeParser.ParseFile(request.Format ?? "", request.ContentText, request.DocumentSha256);
            parsedRows = parsed.Rows;
            docSha = parsed.DocumentSha256;
        }
        else if (request.Rows is { Length: > 0 })
        {
            if (string.IsNullOrWhiteSpace(request.DocumentSha256))
                throw new MarketDataException("iso_ftr_input", "Structured award staging requires an explicit 64-character documentSha256.");
            parsedRows = [..request.Rows.Select((r, i) => IsoFtrAwardIntakeParser.ValidateRow(r, i + 1))];
            docSha = request.DocumentSha256.Trim();
        }
        else
        {
            throw new MarketDataException("iso_ftr_award_empty", "Supply a retained CSV/JSON award file or structured award rows.");
        }

        // Resolve external account IDs and verify all rows pin one exact ISO reference revision
        var acctRead = await ReadAccountsAndMappings(connection, isoCode, ct);
        var acctByExternal = new Dictionary<string, (Guid Id, Guid RefCat, Guid RefRev)>(StringComparer.Ordinal);
        foreach (var a in acctRead.GetProperty("accounts").EnumerateArray())
            acctByExternal[a.Text("externalAccountId")] = (a.Id("id"), a.Id("isoReferenceCatalogId"), a.Id("isoReferenceRevisionId"));

        Guid? batchRefCat = null;
        Guid? batchRefRev = null;
        foreach (var row in parsedRows)
        {
            if (!acctByExternal.TryGetValue(row.ExternalAccountId, out var acct))
                throw new MarketDataException("iso_ftr_account_missing", $"ISO account '{row.ExternalAccountId}' is not registered for ISO '{isoCode}'.");
            if (batchRefCat is null)
            {
                batchRefCat = acct.RefCat;
                batchRefRev = acct.RefRev;
            }
            else if (batchRefCat != acct.RefCat || batchRefRev != acct.RefRev)
            {
                throw new MarketDataException("iso_ftr_input", "All award rows in a single batch must belong to accounts pinned to the same ISO reference revision.");
            }
        }

        var topoStore = new IsoTopologyStore(database);
        var topo = await topoStore.ReadTopology(connection, batchRefCat, batchRefRev, isoCode, request.NetworkModelId, null, "", 200, 0, ct);
        var nodesByCode = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        void CollectNodes(JsonElement page)
        {
            foreach (var n in page.GetProperty("rows").EnumerateArray())
            {
                var code = n.Text("nodeCode");
                if (!nodesByCode.TryGetValue(code, out var list)) nodesByCode[code] = list = [];
                list.Add(n.Id("id"));
            }
        }
        CollectNodes(topo.GetProperty("nodesPage"));
        var offset = 200;
        while (topo.GetProperty("nodesPage").GetProperty("hasMore").GetBoolean())
        {
            if (offset > 100000)
                throw new MarketDataException("iso_ftr_input", "Specify a network model to narrow pricing node lookup before staging awards.");
            topo = await topoStore.ReadTopology(connection, batchRefCat, batchRefRev, isoCode, request.NetworkModelId, null, "", 200, offset, ct);
            CollectNodes(topo.GetProperty("nodesPage"));
            offset += 200;
        }
        var touByCode = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var t in topo.GetProperty("touClasses").EnumerateArray())
            touByCode[t.Text("touClassCode")] = t.Id("id");

        Guid ResolveNode(string code)
        {
            if (!nodesByCode.TryGetValue(code, out var matches) || matches.Count == 0)
                throw new MarketDataException("iso_ftr_node_missing", $"Pricing node '{code}' is not registered for ISO '{isoCode}'.");
            if (matches.Count > 1)
                throw new MarketDataException("iso_ftr_node_ambiguous", $"Pricing node code '{code}' matches multiple network models; supply networkModelId to disambiguate.");
            return matches[0];
        }

        var resolvedRows = new List<object>(parsedRows.Length);
        foreach (var row in parsedRows)
        {
            var acctId = acctByExternal[row.ExternalAccountId].Id;
            if (!touByCode.TryGetValue(row.TouClassCode, out var touId))
                throw new MarketDataException("iso_ftr_tou_missing", $"TOU class '{row.TouClassCode}' is not registered for ISO '{isoCode}'.");
            var srcId = ResolveNode(row.SourceNodeCode);
            var sinkId = ResolveNode(row.SinkNodeCode);
            resolvedRows.Add(new
            {
                externalAwardId = row.ExternalAwardId,
                isoAccountId = acctId,
                sourceNodeId = srcId,
                sinkNodeId = sinkId,
                touClassId = touId,
                touClassCode = row.TouClassCode,
                deliveryFrom = row.DeliveryFrom,
                deliveryTo = row.DeliveryTo,
                mwQuantity = row.MwQuantity,
                clearingPrice = row.ClearingPrice,
                priceUnitBasis = row.PriceUnitBasis,
                billingSchedulePolicy = row.BillingSchedulePolicy,
                valuationPolicy = row.ValuationPolicy,
                acquisitionKind = row.AcquisitionKind,
                currencyCode = row.CurrencyCode,
            });
        }

        return await CallJson(connection, "security.iso_ftr_stage_award_batch", request.RequestId, new
        {
            isoMarketCode = isoCode,
            auctionId = request.AuctionId,
            provenanceKind = request.ProvenanceKind,
            documentSha256 = docSha,
            rows = resolvedRows,
        }, ct);
    }

    public async Task<JsonElement> ReadAwardBatches(NpgsqlConnection connection, string? isoMarketCode, Guid? auctionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT security.iso_ftr_read_award_batches($1,$2,$3)::text", connection);
        cmd.Parameters.AddWithValue(database.Manifest.CatalogId);
        cmd.Parameters.AddWithValue((object?)NullIfBlank(isoMarketCode) ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)auctionId ?? DBNull.Value);
        return ParseJson((string)(await cmd.ExecuteScalarAsync(ct))!);
    }

    public async Task<JsonElement> BookStagedAwards(
        NpgsqlConnection connection,
        BookStagedIsoFtrAwardsRequest request,
        DateTimeOffset executedAt,
        CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        RequireGuid(request.AccountMappingId, "iso_ftr_input", "Supply an explicit accountMappingId.");
        if (request.StagedRowIds is null || request.StagedRowIds.Length == 0 || request.StagedRowIds.Length > 500 ||
            request.StagedRowIds.Distinct().Count() != request.StagedRowIds.Length)
            throw new MarketDataException("iso_ftr_input", "Select 1 to 500 distinct staged award rows to book.");

        var envelope = BuildBookAwardsCommandEnvelope(request);
        if (await CheckRequestReplay(connection, "BookTrade", request.RequestId, "book_staged_awards", envelope, ct) is { } replayed)
            return replayed;

        var acctData = await ReadAccountsAndMappings(connection, null, ct);
        JsonElement? mapping = null;
        foreach (var m in acctData.GetProperty("mappings").EnumerateArray())
        {
            if (m.Id("id") == request.AccountMappingId) { mapping = m; break; }
        }
        if (mapping is null)
            throw new MarketDataException("iso_ftr_mapping_mismatch", "Selected account-to-book mapping was not found.");

        var mappedAcctId = mapping.Value.Id("isoAccountId");
        JsonElement? account = null;
        foreach (var a in acctData.GetProperty("accounts").EnumerateArray())
        {
            if (a.Id("id") == mappedAcctId) { account = a; break; }
        }
        if (account is null)
            throw new MarketDataException("iso_ftr_account_missing", "Mapped ISO participant account was not found.");

        var staged = await ReadAwardBatches(connection, account.Value.Text("isoMarketCode"), null, ct);
        var byRowId = staged.GetProperty("rows").EnumerateArray().ToDictionary(r => r.Id("id"));
        var bookedResults = new List<object>(request.StagedRowIds.Length);

        for (var i = 0; i < request.StagedRowIds.Length; i++)
        {
            var rowId = request.StagedRowIds[i];
            if (!byRowId.TryGetValue(rowId, out var row))
                throw new MarketDataException("iso_ftr_award_missing", $"Staged award row {rowId} was not found.");
            if (row.Id("isoAccountId") != mappedAcctId)
                throw new MarketDataException("iso_ftr_mapping_mismatch", $"Staged award '{row.Text("externalAwardId")}' belongs to a different ISO account than the selected mapping.");

            var bookReqId = OperationIdentity.For("iso_ftr_award_book_row_v1", request.RequestId, i);
            var linkReqId = OperationIdentity.For("iso_ftr_award_link_row_v1", request.RequestId, i);

            var bookReq = new BookIsoFtrObligationRequest(
                bookReqId,
                request.SnapshotId,
                null,
                mapping.Value.Id("bookId"),
                request.DefinitionRevisionId,
                account.Value.Id("isoReferenceCatalogId"),
                account.Value.Id("isoReferenceRevisionId"),
                row.Text("isoMarketCode"),
                mappedAcctId,
                row.Id("sourceNodeId"),
                row.Id("sinkNodeId"),
                row.Id("touClassId"),
                row.Text("deliveryFrom"),
                row.Text("deliveryTo"),
                row.Text("valuationPolicy"),
                request.ActualRuleVersion,
                row.Text("billingSchedulePolicy"),
                row.Text("priceUnitBasis"),
                row.Text("clearingPrice"),
                row.Text("mwQuantity"),
                row.Text("acquisitionKind"),
                null,
                null,
                row.Id("auctionId"),
                row.Text("externalAwardId"),
                request.TradeDate,
                account.Value.Id("legalEntityId"),
                account.Value.GetProperty("legalEntityRevision").GetInt32(),
                mapping.Value.Id("counterpartyId"),
                mapping.Value.GetProperty("counterpartyRevision").GetInt32(),
                request.UpfrontPaymentAtUtc,
                request.PaymentLagDays,
                request.Periods,
                request.Memo);

            var booked = await BookObligation(connection, bookReq, executedAt, ct);
            var tradeId = booked.Id("tradeId");
            await using var linkCmd = new NpgsqlCommand("SELECT security.iso_ftr_link_award_booking($1,$2,$3,$4,$5)::text", connection);
            linkCmd.Parameters.AddWithValue(database.Manifest.CatalogId);
            linkCmd.Parameters.AddWithValue(linkReqId);
            linkCmd.Parameters.AddWithValue(rowId);
            linkCmd.Parameters.AddWithValue(request.AccountMappingId);
            linkCmd.Parameters.AddWithValue(tradeId);
            var linked = ParseJson((string)(await linkCmd.ExecuteScalarAsync(ct))!);
            bookedResults.Add(new
            {
                stagedRowId = rowId,
                externalAwardId = row.Text("externalAwardId"),
                tradeId,
                tradeReference = booked.Text("tradeReference"),
                instrumentId = booked.Id("instrumentId"),
                bindingId = booked.Id("bindingId"),
                instrumentReused = booked.GetProperty("instrumentReused").GetBoolean(),
                replayed = linked.TryGetProperty("replayed", out var rep) && rep.GetBoolean(),
            });
        }

        var outcomeObj = new
        {
            requestId = request.RequestId,
            bookedCount = bookedResults.Count,
            bookings = bookedResults,
            replayed = false,
        };
        await using var receiptCmd = new NpgsqlCommand("SELECT security.iso_ftr_record_batch_receipt($1,$2,$3::jsonb,$4::jsonb)::text", connection);
        receiptCmd.Parameters.AddWithValue(database.Manifest.CatalogId);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.AddWithValue(JsonSerializer.Serialize(envelope, Json));
        receiptCmd.Parameters.AddWithValue(JsonSerializer.Serialize(outcomeObj, Json));
        return ParseJson((string)(await receiptCmd.ExecuteScalarAsync(ct))!);
    }

    public async Task<JsonElement> RecordFundingFactors(NpgsqlConnection connection, RecordIsoFtrFundingFactorsRequest request, CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        var (refCat, refRev) = ResolveWriteReference(request.IsoReferenceCatalogId, request.IsoReferenceRevisionId);
        if (request.Factors is null || request.Factors.Length == 0 || request.Factors.Length > 2000)
            throw new MarketDataException("iso_ftr_input", "Supply 1 to 2,000 hourly congestion funding factor entries.");

        var normalized = request.Factors.Select(f =>
        {
            var s = ParseUtcInstant(f.HourStartUtc, "iso_ftr_input");
            var e = ParseUtcInstant(f.HourEndUtc, "iso_ftr_input");
            if (e - s != TimeSpan.FromHours(1))
                throw new MarketDataException("iso_ftr_funding_ratio", "Funding factor window must be exactly one UTC hour.");
            if (f.FundingNumerator < 0 || f.FundingDenominator <= 0 || f.FundingNumerator > f.FundingDenominator)
                throw new MarketDataException("iso_ftr_funding_ratio", "Hourly funding ratio must lie in [0, 1].");
            if (f.RevisionNumber < 1)
                throw new MarketDataException("iso_ftr_input", "Funding factor revisionNumber must be positive.");
            return new
            {
                hourStartUtc = s.ToString("O", CultureInfo.InvariantCulture),
                hourEndUtc = e.ToString("O", CultureInfo.InvariantCulture),
                fundingNumerator = f.FundingNumerator,
                fundingDenominator = f.FundingDenominator,
                revisionNumber = f.RevisionNumber,
            };
        }).ToArray();

        return await CallJson(connection, "security.iso_ftr_record_funding_factors", request.RequestId, new
        {
            isoReferenceCatalogId = refCat,
            isoReferenceRevisionId = refRev,
            isoMarketCode = request.IsoMarketCode?.Trim(),
            provenanceKind = request.ProvenanceKind,
            documentSha256 = request.DocumentSha256?.Trim(),
            factors = normalized,
        }, ct);
    }

    public async Task<object> DetermineAccountHourFunding(
        NpgsqlConnection connection,
        DetermineIsoFtrAccountHourFundingRequest request,
        CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        RequireGuid(request.IsoAccountId, "iso_ftr_input", "Supply a valid isoAccountId.");
        var hourStart = ParseUtcInstant(request.HourStartUtc, "iso_ftr_funding");
        var hourEnd = hourStart.AddHours(1);
        IsoFtrFundingAttributionPolicy? attrPolicy = string.IsNullOrWhiteSpace(request.AttributionPolicy)
            ? null
            : IsoFtrWire.ParseAttributionPolicy(request.AttributionPolicy);

        var commandEnvelope = new
        {
            isoAccountId = request.IsoAccountId,
            hourStartUtc = hourStart.ToString("O", CultureInfo.InvariantCulture),
            attributionPolicy = attrPolicy is null ? null : IsoFtrWire.Wire(attrPolicy.Value)
        };
        if (await CheckRequestReplay(connection, "AmendTrade", request.RequestId, "record_account_hour_determination", commandEnvelope, ct) is { } replayed)
            return replayed;

        // Certify all committed trading & DA LMP publications into knowledge_receipts before reading actuals
        var captured = await new KnowledgeResolver(database.Manifest.CatalogId).Source(
            connection,
            new ContextCaptureRequest(DateOnly.FromDateTime(hourStart.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null, "current"),
            ct);
        var knownAt = SchedulePreview.ParseAt(captured.Context.KnownAt);

        var acctData = await ReadAccountsAndMappings(connection, null, ct);
        JsonElement? account = null;
        foreach (var a in acctData.GetProperty("accounts").EnumerateArray())
        {
            if (a.Id("id") == request.IsoAccountId) { account = a; break; }
        }
        if (account is null)
            throw new MarketDataException("iso_ftr_account_missing", "Selected ISO participant account was not found.");

        var isoCode = account.Value.Text("isoMarketCode");
        var refCat = account.Value.Id("isoReferenceCatalogId");
        var refRev = account.Value.Id("isoReferenceRevisionId");
        var topoStore = new IsoTopologyStore(database);
        var (accountContract, _, _) = await topoStore.LoadContractAndCalendar(connection, refCat, refRev, isoCode, null, null, ct);

        // Find latest visible hourly funding factor for (isoCode, hourStart)
        var fundingData = await ReadFundingRaw(connection, request.IsoAccountId, isoCode, ct);
        JsonElement? factorRow = null;
        foreach (var f in fundingData.GetProperty("fundingFactors").EnumerateArray())
        {
            var fs = DateTimeOffset.Parse(f.Text("hourStartUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            if (fs == hourStart) { factorRow = f; break; }
        }
        if (factorRow is null)
            throw new MarketDataException("iso_ftr_funding_factor_missing",
                $"No certified hourly congestion funding factor is recorded for '{isoCode}' at {hourStart:O}.");

        var ratio = new ExactRatio(
            factorRow.Value.GetProperty("fundingNumerator").GetInt64(),
            factorRow.Value.GetProperty("fundingDenominator").GetInt64());

        // Read all visible primary FTR positions belonging to this account
        var positions = await IsoFtrPositions.Read(connection, database.Manifest, [], [], ct);
        var accountPrimary = positions
            .Where(p => p.Head.Id("iso_account_id") == request.IsoAccountId &&
                        p.AcquisitionKind is "primary_auction" or "arr_self_schedule_zero_cost")
            .ToArray();

        var targets = new List<IsoFtrAccountHourTradeTarget>();
        var marketCache = new Dictionary<(Guid RefCat, Guid RefRev, string Iso), (IsoMarketContract Contract, PowerClock Clock)>();
        var actualCache = new Dictionary<(Guid RefCat, Guid RefRev, Guid NodeId), Dictionary<DateTimeOffset, ExactUnitPrice>>();

        async Task<(IsoMarketContract Contract, PowerClock Clock)> LoadPositionMarket(IsoFtrPosition pos)
        {
            var key = (pos.Reference.CatalogId, pos.Reference.RevisionId, pos.IsoMarketCode);
            if (!marketCache.TryGetValue(key, out var loaded))
            {
                var (c, clk, _) = await topoStore.LoadContractAndCalendar(connection, key.CatalogId, key.RevisionId, key.IsoMarketCode, null, null, ct);
                marketCache[key] = loaded = (c, clk);
            }
            return loaded;
        }

        async Task<ExactUnitPrice> NodeActualPrice(IsoMarketContract posContract, PowerClock posClock, DateOnly posOpDate, PriceUnit posEnergyUnit, Guid nodeId)
        {
            var cacheKey = (posContract.Reference.CatalogId, posContract.Reference.RevisionId, nodeId);
            if (!actualCache.TryGetValue(cacheKey, out var byHour))
            {
                var loaded = await IsoFtrPortfolio.LoadNodeDaActuals(
                    connection, database.Manifest.CatalogId, posContract, nodeId,
                    posOpDate.AddDays(-1), posOpDate.AddDays(2), posClock, posEnergyUnit, knownAt, ct);
                actualCache[cacheKey] = byHour = loaded.ToDictionary(a => a.Start, a => ExactUnitPrice.FromPrice(a.Price));
            }
            if (!byHour.TryGetValue(hourStart, out var price))
                throw new MarketDataException("interval_actual_missing",
                    $"Captured DA settlement price is missing for node {nodeId} at {hourStart:O}.");
            return price;
        }

        foreach (var pos in accountPrimary)
        {
            if (pos.IsoMarketCode != isoCode)
                throw new MarketDataException("iso_ftr_funding", "All positions on an ISO account must belong to the account's ISO market.");
            var (posContract, posClock) = await LoadPositionMarket(pos);
            if (posContract.Currency.Code != accountContract.Currency.Code || posContract.EnergyQuantity != accountContract.EnergyQuantity)
                throw new MarketDataException("iso_ftr_funding", "All positions on an ISO account must share the account currency and energy quantity.");

            var posOpDate = posClock.OperatingDate(hourStart);
            var dFrom = DateOnly.ParseExact(pos.From, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var dTo = DateOnly.ParseExact(pos.To, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (posOpDate < dFrom || posOpDate >= dTo) continue;

            // Check whether hourStart is an eligible TOU hour for this FTR under its pinned market clock
            var firstCong = pos.Members.EnumerateArray().First(m => m.Text("role") is "sink_congestion" or "path_congestion");
            var gridEl = firstCong.GetProperty("terms").GetProperty("touGrid");
            var grid = new IsoFtrTouGridTerm(
                gridEl.Text("clockFingerprint"),
                gridEl.GetProperty("intervalMinutes").GetInt32(),
                gridEl.Text("nonHolidaysMask"),
                gridEl.Text("holidaysMask"),
                [..gridEl.GetProperty("holidays").EnumerateArray().Select(d => DateOnly.ParseExact(d.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture))]);
            var dayHours = grid.CompileHours(posOpDate, posOpDate.AddDays(1), posClock);
            if (!dayHours.Any(h => h.Start == hourStart)) continue;

            var posEnergyUnit = new PriceUnit(posContract.Currency, posContract.EnergyQuantity, ExactDecimal.Parse("1"));
            var srcNode = pos.Instrument.Id("source_node_id");
            var sinkNode = pos.Instrument.Id("sink_node_id");
            var srcPrice = await NodeActualPrice(posContract, posClock, posOpDate, posEnergyUnit, srcNode);
            var sinkPrice = await NodeActualPrice(posContract, posClock, posOpDate, posEnergyUnit, sinkNode);
            var diff = sinkPrice.Subtract(srcPrice);
            var unitPayoff = posContract.CongestionPayoffSign == 1 ? diff : diff.Scale(ExactDecimal.Parse("-1"));

            targets.Add(new IsoFtrAccountHourTradeTarget(
                pos.Trade, pos.Binding, srcNode, sinkNode, pos.MwQuantity, unitPayoff));
        }

        var settled = IsoFtrAccountHourSettlement.Calculate(
            request.IsoAccountId, isoCode, hourStart, hourEnd, accountContract.Currency, ratio, targets);
        var attributed = attrPolicy is { } pol
            ? IsoFtrFundingAttribution.AttributeShortfall(settled, pol).ToDictionary(a => a.BindingId, a => a.AttributedShortfall)
            : new Dictionary<Guid, ExactMoney>();
        var zero = ExactMoney.Parse("0", accountContract.Currency);

        var persisted = await CallJson(connection, "security.iso_ftr_record_account_hour_determination", request.RequestId, new
        {
            commandEnvelope,
            isoAccountId = request.IsoAccountId,
            isoMarketCode = isoCode,
            hourStartUtc = hourStart.ToString("O", CultureInfo.InvariantCulture),
            hourEndUtc = hourEnd.ToString("O", CultureInfo.InvariantCulture),
            fundingFactorId = factorRow.Value.Id("id"),
            currencyCode = accountContract.Currency.Code,
            grossPositiveNum = settled.GrossPositiveTargets.Numerator,
            grossPositiveDen = settled.GrossPositiveTargets.Denominator,
            grossNegativeNum = settled.GrossNegativeTargets.Numerator,
            grossNegativeDen = settled.GrossNegativeTargets.Denominator,
            netTargetNum = settled.NetTarget.Numerator,
            netTargetDen = settled.NetTarget.Denominator,
            fundedNum = settled.FundedAmount.Numerator,
            fundedDen = settled.FundedAmount.Denominator,
            shortfallNum = settled.FundingShortfall.Numerator,
            shortfallDen = settled.FundingShortfall.Denominator,
            attributionPolicy = attrPolicy is null ? null : IsoFtrWire.Wire(attrPolicy.Value),
            tradeTargets = settled.TradeTargets.Select(t =>
            {
                var sh = attributed.GetValueOrDefault(t.BindingId, zero);
                return new
                {
                    tradeId = t.TradeId,
                    bindingId = t.BindingId,
                    sourceNodeId = t.SourceNodeId,
                    sinkNodeId = t.SinkNodeId,
                    mwQuantity = t.MwQuantity.ToString(),
                    unitPayoffNum = t.UnitHourlyPayoff.Numerator,
                    unitPayoffDen = t.UnitHourlyPayoff.Denominator,
                    targetNum = t.TargetAllocation.Numerator,
                    targetDen = t.TargetAllocation.Denominator,
                    attributedShortfallNum = sh.Numerator,
                    attributedShortfallDen = sh.Denominator,
                };
            }).ToArray(),
        }, ct);

        return new
        {
            determinationId = persisted.Id("determinationId"),
            replayed = persisted.TryGetProperty("replayed", out var rep) && rep.GetBoolean(),
            created = !persisted.TryGetProperty("created", out var cr) || cr.GetBoolean(),
            isoAccountId = request.IsoAccountId,
            isoMarketCode = isoCode,
            hourStartUtc = hourStart.ToString("O", CultureInfo.InvariantCulture),
            hourEndUtc = hourEnd.ToString("O", CultureInfo.InvariantCulture),
            fundingRatio = $"{ratio.Numerator}/{ratio.Denominator}",
            grossPositiveTargets = settled.GrossPositiveTargets.ToExactString(),
            grossNegativeTargets = settled.GrossNegativeTargets.ToExactString(),
            netTarget = settled.NetTarget.ToExactString(),
            fundedAmount = settled.FundedAmount.ToExactString(),
            fundingShortfall = settled.FundingShortfall.ToExactString(),
            tradeTargets = settled.TradeTargets.Select(t => new
            {
                tradeId = t.TradeId,
                bindingId = t.BindingId,
                mwQuantity = t.MwQuantity.ToString(),
                targetAllocation = t.TargetAllocation.ToExactString(),
                attributedShortfall = attributed.GetValueOrDefault(t.BindingId, zero).ToExactString(),
            }).ToArray(),
        };
    }

    public async Task<JsonElement> RecordExcessAllocation(NpgsqlConnection connection, RecordIsoFtrExcessAllocationRequest request, CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        RequireGuid(request.IsoAccountId, "iso_ftr_input", "Supply a valid isoAccountId.");
        var from = ParseDate(request.PeriodFrom, "iso_ftr_excess_allocation");
        var to = ParseDate(request.PeriodTo, "iso_ftr_excess_allocation");
        var kind = IsoFtrWire.ParseExcessAllocationKind(request.AllocationKind);
        var acctData = await ReadAccountsAndMappings(connection, null, ct);
        JsonElement? account = null;
        foreach (var a in acctData.GetProperty("accounts").EnumerateArray())
        {
            if (a.Id("id") == request.IsoAccountId) { account = a; break; }
        }
        if (account is null)
            throw new MarketDataException("iso_ftr_account_missing", "Selected ISO participant account was not found.");

        var refRev = new ReferenceRevision(account.Value.Id("isoReferenceCatalogId"), account.Value.Id("isoReferenceRevisionId"));
        var ccyKey = new ReferenceKey(refRev, request.CurrencyCode?.Trim() ?? "");
        var amount = ExactMoney.Parse(request.Amount, ccyKey);
        _ = new IsoFtrPeriodExcessAllocation(
            Guid.NewGuid(), request.IsoAccountId, account.Value.Text("isoMarketCode"),
            from, to, kind, amount, request.RevisionNumber, request.ProvenanceKind, request.DocumentSha256);

        return await CallJson(connection, "security.iso_ftr_record_excess_allocation", request.RequestId, new
        {
            isoAccountId = request.IsoAccountId,
            isoMarketCode = account.Value.Text("isoMarketCode"),
            periodFrom = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            periodTo = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            allocationKind = IsoFtrWire.Wire(kind),
            amountNumerator = amount.Numerator,
            amountDenominator = amount.Denominator,
            currencyCode = ccyKey.Code,
            revisionNumber = request.RevisionNumber,
            provenanceKind = request.ProvenanceKind,
            documentSha256 = request.DocumentSha256.Trim(),
        }, ct);
    }

    public async Task<JsonElement> RecordPayment(NpgsqlConnection connection, RecordIsoFtrPaymentRequest request, CancellationToken ct)
    {
        RequireGuid(request.RequestId, "iso_ftr_input", "Supply a valid requestId.");
        RequireGuid(request.TradeId, "iso_ftr_input", "Supply a valid tradeId.");
        RequireGuid(request.BindingId, "iso_ftr_input", "Supply a valid bindingId.");
        if (request.InstallmentOrdinal < 0)
            throw new MarketDataException("iso_ftr_payment_ordinal", "Installment ordinal must be non-negative.");
        var detAt = ParseUtcInstant(request.DeterminedAtUtc, "iso_ftr_input");
        var paidAt = ParseUtcInstant(request.PaidAtUtc, "iso_ftr_input");
        if (paidAt < detAt)
            throw new MarketDataException("iso_ftr_input", "Payment instant cannot precede determination instant.");

        var dummyCcy = new ReferenceKey(new ReferenceRevision(database.Manifest.ReferenceCatalogId, database.Manifest.ReferenceRevisionId), request.CurrencyCode?.Trim() ?? "");
        var amount = ExactMoney.Parse(request.Amount, dummyCcy);
        if (amount.Numerator == "0")
            throw new MarketDataException("iso_ftr_input", "Recorded payment allocation amount must be non-zero.");

        return await CallJson(connection, "security.iso_ftr_record_payment", request.RequestId, new
        {
            tradeId = request.TradeId,
            bindingId = request.BindingId,
            installmentOrdinal = request.InstallmentOrdinal,
            paymentReference = request.PaymentReference?.Trim(),
            determinedAt = detAt.ToString("O", CultureInfo.InvariantCulture),
            paidAt = paidAt.ToString("O", CultureInfo.InvariantCulture),
            amountNumerator = amount.Numerator,
            amountDenominator = amount.Denominator,
            currencyCode = dummyCcy.Code,
        }, ct);
    }

    public async Task<object> ReadFunding(NpgsqlConnection connection, Guid? isoAccountId, string? isoMarketCode, CancellationToken ct)
    {
        var acctMap = await ReadAccountsAndMappings(connection, isoMarketCode, ct);
        var raw = await ReadFundingRaw(connection, isoAccountId, isoMarketCode, ct);

        // Compute exact server-backed summaries per (account, currency) via IsoFtrPeriodFundingSummary.Summarize
        var summaries = new List<object>();
        var rawDets = raw.GetProperty("accountHourDeterminations").EnumerateArray().ToArray();
        var rawExcess = raw.GetProperty("excessAllocations").EnumerateArray().ToArray();
        var detsByAccount = rawDets
            .GroupBy(d => (AccountId: d.Id("isoAccountId"), Iso: d.Text("isoMarketCode"), Ccy: d.Text("currencyCode")))
            .ToDictionary(g => g.Key, g => g.ToArray());
        var excessByAccount = rawExcess
            .GroupBy(e => (AccountId: e.Id("isoAccountId"), Iso: e.Text("isoMarketCode"), Ccy: e.Text("currencyCode")))
            .ToDictionary(g => g.Key, g => g.ToArray());

        var allKeys = detsByAccount.Keys.Union(excessByAccount.Keys).OrderBy(k => k.Iso).ThenBy(k => k.AccountId);
        var dummyRev = new ReferenceRevision(database.Manifest.ReferenceCatalogId, database.Manifest.ReferenceRevisionId);
        static ExactMoney ParseFraction(JsonElement el, string nKey, string dKey, ReferenceKey ccy)
        {
            var num = BigInteger.Parse(el.Text(nKey), CultureInfo.InvariantCulture);
            var den = BigInteger.Parse(el.Text(dKey), CultureInfo.InvariantCulture);
            return ExactMoney.Parse($"{num}/{den}", ccy);
        }

        var latestDetIds = new HashSet<Guid>();
        var latestExcessIds = new HashSet<Guid>();

        foreach (var key in allKeys)
        {
            var ccy = new ReferenceKey(dummyRev, key.Ccy);
            var latestHourly = new List<IsoFtrAccountHourSettlement>();
            if (detsByAccount.TryGetValue(key, out var dets))
            {
                var seenHours = new HashSet<string>(StringComparer.Ordinal);
                foreach (var d in dets)
                {
                    if (!seenHours.Add(d.Text("hourStartUtc"))) continue;
                    latestDetIds.Add(d.Id("id"));
                    var hStart = DateTimeOffset.Parse(d.Text("hourStartUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
                    var hEnd = DateTimeOffset.Parse(d.Text("hourEndUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
                    var ratio = new ExactRatio(d.GetProperty("fundingNumerator").GetInt64(), d.GetProperty("fundingDenominator").GetInt64());
                    latestHourly.Add(new IsoFtrAccountHourSettlement(
                        key.AccountId, key.Iso, hStart, hEnd, ccy, ratio,
                        ParseFraction(d, "grossPositiveNum", "grossPositiveDen", ccy),
                        ParseFraction(d, "grossNegativeNum", "grossNegativeDen", ccy),
                        ParseFraction(d, "netTargetNum", "netTargetDen", ccy),
                        ParseFraction(d, "fundedNum", "fundedDen", ccy),
                        ParseFraction(d, "shortfallNum", "shortfallDen", ccy),
                        []));
                }
            }
            var latestExcess = new List<IsoFtrPeriodExcessAllocation>();
            if (excessByAccount.TryGetValue(key, out var exRows))
            {
                var seenExcess = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in exRows)
                {
                    var ek = $"{e.Text("periodFrom")}|{e.Text("periodTo")}|{e.Text("allocationKind")}";
                    if (!seenExcess.Add(ek)) continue;
                    latestExcessIds.Add(e.Id("id"));
                    latestExcess.Add(new IsoFtrPeriodExcessAllocation(
                        e.Id("id"), key.AccountId, key.Iso,
                        DateOnly.ParseExact(e.Text("periodFrom"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        DateOnly.ParseExact(e.Text("periodTo"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        IsoFtrWire.ParseExcessAllocationKind(e.Text("allocationKind")),
                        ParseFraction(e, "amountNumerator", "amountDenominator", ccy),
                        e.GetProperty("revisionNumber").GetInt32(),
                        e.Text("provenanceKind"),
                        e.Text("documentSha256")));
                }
            }
            var periodSummary = IsoFtrPeriodFundingSummary.Summarize(key.AccountId, key.Iso, ccy, latestHourly, latestExcess);
            summaries.Add(new
            {
                isoAccountId = periodSummary.IsoAccountId,
                isoMarketCode = periodSummary.IsoMarketCode,
                currencyCode = periodSummary.Currency.Code,
                settledHoursCount = periodSummary.SettledHoursCount,
                totalNetTargets = periodSummary.TotalNetTargets.ToExactString(),
                totalHourlyShortfalls = periodSummary.TotalHourlyShortfalls.ToExactString(),
                totalHourlyFunded = periodSummary.TotalHourlyFunded.ToExactString(),
                totalPeriodExcessAllocations = periodSummary.TotalPeriodExcessAllocations.ToExactString(),
                netPeriodFundedCash = periodSummary.NetPeriodFundedCash.ToExactString(),
            });
        }

        // Format rational amounts for human display while keeping exact fractions available and flagging superseded revisions
        var formattedDets = rawDets.Select(d =>
        {
            var id = d.Id("id");
            var ccy = new ReferenceKey(dummyRev, d.Text("currencyCode"));
            string Fmt(string n, string dn) => ParseFraction(d, n, dn, ccy).ToExactString();
            return new
            {
                id,
                isLatestRevision = latestDetIds.Contains(id),
                isoAccountId = d.Id("isoAccountId"),
                externalAccountId = d.Text("externalAccountId"),
                isoMarketCode = d.Text("isoMarketCode"),
                hourStartUtc = d.Text("hourStartUtc"),
                hourEndUtc = d.Text("hourEndUtc"),
                fundingRatio = $"{d.GetProperty("fundingNumerator").GetInt64()}/{d.GetProperty("fundingDenominator").GetInt64()}",
                currencyCode = d.Text("currencyCode"),
                grossPositiveTargets = Fmt("grossPositiveNum", "grossPositiveDen"),
                grossNegativeTargets = Fmt("grossNegativeNum", "grossNegativeDen"),
                netTarget = Fmt("netTargetNum", "netTargetDen"),
                fundedAmount = Fmt("fundedNum", "fundedDen"),
                fundingShortfall = Fmt("shortfallNum", "shortfallDen"),
                attributionPolicy = d.OptionalText("attributionPolicy"),
                tradeTargets = d.GetProperty("tradeTargets"),
            };
        }).ToArray();

        var formattedExcess = rawExcess.Select(e =>
        {
            var id = e.Id("id");
            var ccy = new ReferenceKey(dummyRev, e.Text("currencyCode"));
            var amt = ParseFraction(e, "amountNumerator", "amountDenominator", ccy);
            return new
            {
                id,
                isLatestRevision = latestExcessIds.Contains(id),
                isoAccountId = e.Id("isoAccountId"),
                externalAccountId = e.Text("externalAccountId"),
                isoMarketCode = e.Text("isoMarketCode"),
                periodFrom = e.Text("periodFrom"),
                periodTo = e.Text("periodTo"),
                allocationKind = e.Text("allocationKind"),
                amount = amt.ToExactString(),
                currencyCode = e.Text("currencyCode"),
                revisionNumber = e.GetProperty("revisionNumber").GetInt32(),
                provenanceKind = e.Text("provenanceKind"),
                documentSha256 = e.Text("documentSha256"),
            };
        }).ToArray();

        return new
        {
            accounts = acctMap.GetProperty("accounts"),
            fundingFactors = raw.GetProperty("fundingFactors"),
            accountHourDeterminations = formattedDets,
            excessAllocations = formattedExcess,
            summaries,
        };
    }

    public async Task<object> ReadTradeDetail(NpgsqlConnection connection, InputFrame? frame, Guid tradeId, CancellationToken ct)
    {
        var positions = await IsoFtrPositions.Read(connection, database.Manifest, [], [], ct, trade: tradeId);
        if (positions.IsEmpty)
            throw new MarketDataException("iso_ftr_trade_missing", "The requested ISO FTR obligation trade was not found.");
        var pos = positions.Single();
        IsoFtrPositionValuationSummary? summary = null;
        string? valuationError = null;
        if (frame is not null)
        {
            try
            {
                var details = await IsoFtrPortfolio.EvaluateDetails(connection, database, frame, [pos], ct);
                summary = details.GetValueOrDefault((pos.Trade, pos.Binding));
            }
            catch (MarketDataException ex)
            {
                valuationError = ex.Message;
            }
        }

        var formattedPayments = pos.Payments.ValueKind == JsonValueKind.Array
            ? pos.Payments.EnumerateArray().Select(pm =>
            {
                var num = BigInteger.Parse(pm.Text("amount_numerator"), CultureInfo.InvariantCulture);
                var den = BigInteger.Parse(pm.Text("amount_denominator"), CultureInfo.InvariantCulture);
                var amount = ExactMoney.Parse($"{num}/{den}", pos.Currency);
                return new
                {
                    id = pm.Id("id"),
                    installment_ordinal = pm.GetProperty("installment_ordinal").GetInt32(),
                    payment_reference = pm.Text("payment_reference"),
                    determined_at = pm.Text("determined_at"),
                    paid_at = pm.Text("paid_at"),
                    known_at = pm.OptionalText("known_at"),
                    amount_numerator = pm.Text("amount_numerator"),
                    amount_denominator = pm.Text("amount_denominator"),
                    amountFormatted = amount.ToExactString(),
                    currency_code = pm.Text("currency_code"),
                };
            }).ToArray()
            : [];

        return new
        {
            head = pos.Head,
            book = pos.Book,
            instrument = pos.Instrument,
            members = pos.Members,
            account = pos.Account,
            payments = formattedPayments,
            valuation = summary is null
                ? null
                : new
                {
                    targetAllocationPv = summary.TargetAllocationPv.ToExactString(),
                    acquisitionCostPv = summary.AcquisitionCostPv.ToExactString(),
                    netPresentValue = summary.NetPresentValue.ToExactString(),
                    settledHours = summary.SettledHours,
                    unsettledHours = summary.UnsettledHours,
                    totalHours = summary.TotalHours,
                },
            valuationError,
        };
    }

    private async Task<JsonElement> ReadFundingRaw(NpgsqlConnection connection, Guid? isoAccountId, string? isoMarketCode, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT security.iso_ftr_read_funding($1,$2,$3)::text", connection);
        cmd.Parameters.AddWithValue(database.Manifest.CatalogId);
        cmd.Parameters.AddWithValue((object?)isoAccountId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)NullIfBlank(isoMarketCode) ?? DBNull.Value);
        return ParseJson((string)(await cmd.ExecuteScalarAsync(ct))!);
    }

    internal async Task<(string TouClassCode, TimeOfUse Mask)> LoadTouClassMask(
        NpgsqlConnection connection, Guid refCat, Guid refRev, string isoCode, Guid touClassId, int intervalMinutes, CancellationToken ct)
    {
        var topo = await new IsoTopologyStore(database).ReadTopology(connection, refCat, refRev, isoCode, null, null, "", 1, 0, ct);
        JsonElement? touRow = null;
        foreach (var t in topo.GetProperty("touClasses").EnumerateArray())
        {
            if (t.Id("id") == touClassId) { touRow = t; break; }
        }
        if (touRow is null)
            throw new MarketDataException("iso_ftr_tou_missing", "The selected ISO TOU class was not found in the pinned reference revision.");

        var mask = IsoMarketContract.BuildTouMask(
            touRow.Value.Text("touSelection"),
            intervalMinutes,
            touRow.Value.GetProperty("peakStartHour").GetInt32(),
            touRow.Value.GetProperty("peakEndHour").GetInt32(),
            touRow.Value.GetProperty("peakSaturday").GetBoolean());
        return (touRow.Value.Text("touClassCode"), mask);
    }

    private static (ImmutableArray<IsoFtrPeriodTerm> Sink, ImmutableArray<IsoFtrPeriodTerm> Source, ImmutableArray<IsoFtrPeriodTerm> Path) BuildSettlementPeriods(
        IsoFtrValuationPolicy policy,
        DefinitionRevision defRev,
        DateOnly from,
        DateOnly to,
        int paymentLagDays,
        IsoFtrPeriodInput[]? supplied)
    {
        if (supplied is { Length: > 0 })
        {
            var sink = ImmutableArray.CreateBuilder<IsoFtrPeriodTerm>(supplied.Length);
            var src = ImmutableArray.CreateBuilder<IsoFtrPeriodTerm>(supplied.Length);
            var path = ImmutableArray.CreateBuilder<IsoFtrPeriodTerm>(supplied.Length);
            foreach (var p in supplied)
            {
                var pf = ParseDate(p.DeliveryFrom, "iso_ftr_period");
                var pt = ParseDate(p.DeliveryTo, "iso_ftr_period");
                var pay = ParseUtcInstant(p.PaymentAtUtc, "iso_ftr_period");
                if (policy == IsoFtrValuationPolicy.NodalCongestionCurve)
                {
                    if (string.IsNullOrWhiteSpace(p.SourceCurveCode) || p.SourceContractId is null ||
                        string.IsNullOrWhiteSpace(p.SinkCurveCode) || p.SinkContractId is null)
                        throw new MarketDataException("iso_ftr_curve", "Nodal forward-curve valuation requires explicit source and sink curve contracts for every period.");
                    src.Add(new IsoFtrPeriodTerm(pf, pt, pay, new CurveRequest(new CurveKey(defRev, p.SourceCurveCode.Trim()), new ContractKey(defRev, p.SourceContractId.Value))));
                    sink.Add(new IsoFtrPeriodTerm(pf, pt, pay, new CurveRequest(new CurveKey(defRev, p.SinkCurveCode.Trim()), new ContractKey(defRev, p.SinkContractId.Value))));
                }
                else if (policy == IsoFtrValuationPolicy.PathSpreadCurve)
                {
                    if (string.IsNullOrWhiteSpace(p.PathCurveCode) || p.PathContractId is null)
                        throw new MarketDataException("iso_ftr_curve", "Path-spread valuation requires an explicit corridor spread curve contract for every period.");
                    path.Add(new IsoFtrPeriodTerm(pf, pt, pay, new CurveRequest(new CurveKey(defRev, p.PathCurveCode.Trim()), new ContractKey(defRev, p.PathContractId.Value))));
                }
                else
                {
                    src.Add(new IsoFtrPeriodTerm(pf, pt, pay, null));
                    sink.Add(new IsoFtrPeriodTerm(pf, pt, pay, null));
                }
            }
            return (sink.ToImmutable(), src.ToImmutable(), path.ToImmutable());
        }

        if (policy != IsoFtrValuationPolicy.MarkToAuctionNodal)
            throw new MarketDataException("iso_ftr_curve", "Curve-marked FTR obligations require explicit per-period curve requests.");

        // Single settlement period covering exact [from, to) so monthly, seasonal, and annual MTA auctions match directly
        var payAt = new DateTimeOffset(to.AddDays(paymentLagDays).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        ImmutableArray<IsoFtrPeriodTerm> single = [new IsoFtrPeriodTerm(from, to, payAt, null)];
        return (single, single, []);
    }

    internal static ImmutableArray<IsoFtrAcquisitionInstallment> BuildInstallments(
        IsoMarketContract contract,
        IsoFtrBillingSchedulePolicy billingPolicy,
        DateOnly from,
        DateOnly to,
        PowerClock clock,
        TimeOfUse mask,
        DateOnly[] holidays,
        string? upfrontPaymentAtUtc,
        int paymentLagDays)
    {
        if (billingPolicy is IsoFtrBillingSchedulePolicy.UpfrontAuctionInvoice or IsoFtrBillingSchedulePolicy.SecondaryBilateral)
        {
            if (string.IsNullOrWhiteSpace(upfrontPaymentAtUtc))
                throw new MarketDataException("iso_ftr_acquisition", "Supply an explicit UTC upfront or bilateral invoice payment date.");
            var payAt = ParseUtcInstant(upfrontPaymentAtUtc, "iso_ftr_acquisition");
            return [new IsoFtrAcquisitionInstallment(from, to, payAt, ExactRatio.One)];
        }
        if (billingPolicy == IsoFtrBillingSchedulePolicy.ProRataMonthlyInstallment)
            return IsoFtrAcquisitionSide.BuildProRataMonthlyInstallments(contract, from, to, clock, mask, holidays, paymentLagDays);

        return IsoFtrAcquisitionSide.BuildProRataDailyInstallments(contract, from, to, clock, mask, holidays, paymentLagDays);
    }

    private static object BuildNodeSidePayload(IsoNodeCongestionSide side, string role, int coefficient)
    {
        var id = side.EconomicIdentity;
        return new
        {
            sideKind = "node_congestion",
            role,
            coefficient,
            economicVersion = id.Version,
            economicCanonical = id.Canonical,
            terms = new
            {
                nodeId = side.NodeId,
                touClassCode = side.TouClassCode,
                valuationPolicy = IsoFtrWire.Wire(side.ValuationPolicy),
                touGrid = SerializeTouGrid(side.TouGrid),
                actualRule = new { anchor = side.ActualRule.Anchor, offsetMinutes = side.ActualRule.OffsetMinutes, version = side.ActualRule.Version },
                periods = side.Periods.Select(p => new
                {
                    deliveryFrom = p.DeliveryFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    deliveryTo = p.DeliveryTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    paymentAtUtc = p.PaymentAt.ToString("O", CultureInfo.InvariantCulture),
                    curveCode = p.ForwardCurve?.Curve.Code,
                    contractId = p.ForwardCurve?.Contract.Id,
                }).ToArray(),
            },
        };
    }

    private static object BuildPathSidePayload(IsoPathCongestionSide side)
    {
        var id = side.EconomicIdentity;
        return new
        {
            sideKind = "path_congestion",
            role = "path_congestion",
            coefficient = 1,
            economicVersion = id.Version,
            economicCanonical = id.Canonical,
            terms = new
            {
                sourceNodeId = side.SourceNodeId,
                sinkNodeId = side.SinkNodeId,
                touClassCode = side.TouClassCode,
                touGrid = SerializeTouGrid(side.TouGrid),
                actualRule = new { anchor = side.ActualRule.Anchor, offsetMinutes = side.ActualRule.OffsetMinutes, version = side.ActualRule.Version },
                periods = side.Periods.Select(p => new
                {
                    deliveryFrom = p.DeliveryFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    deliveryTo = p.DeliveryTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    paymentAtUtc = p.PaymentAt.ToString("O", CultureInfo.InvariantCulture),
                    curveCode = p.ForwardCurve?.Curve.Code,
                    contractId = p.ForwardCurve?.Contract.Id,
                }).ToArray(),
            },
        };
    }

    internal static object BuildAcqSidePayload(IsoFtrAcquisitionSide side)
    {
        var id = side.EconomicIdentity;
        return new
        {
            sideKind = "acquisition_cost",
            role = "acquisition_cost",
            coefficient = -1,
            economicVersion = id.Version,
            economicCanonical = id.Canonical,
            terms = new
            {
                billingSchedulePolicy = IsoFtrWire.Wire(side.BillingSchedulePolicy),
                priceUnitBasis = IsoAuctionMarkNormalizer.Wire(side.PriceUnitBasis),
                totalPerMwPrice = side.AcquisitionPrice.Value.ToString(),
                deliveryFrom = side.DeliveryFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                deliveryTo = side.DeliveryTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                installments = side.Installments.Select(inst => new
                {
                    deliveryFrom = inst.DeliveryFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    deliveryTo = inst.DeliveryTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    paymentAtUtc = inst.PaymentAt.ToString("O", CultureInfo.InvariantCulture),
                    allocationNumerator = inst.Allocation.Numerator.ToString(CultureInfo.InvariantCulture),
                    allocationDenominator = inst.Allocation.Denominator.ToString(CultureInfo.InvariantCulture),
                }).ToArray(),
            },
        };
    }

    internal static object SerializeTouGrid(IsoFtrTouGridTerm grid) => new
    {
        clockFingerprint = grid.ClockFingerprint,
        intervalMinutes = grid.IntervalMinutes,
        nonHolidaysMask = grid.NonHolidaysMask,
        holidaysMask = grid.HolidaysMask,
        holidays = grid.Holidays.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray(),
    };

    private async Task<JsonElement> CallJson(NpgsqlConnection connection, string fn, Guid requestId, object body, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand($"SELECT {fn}($1,$2,$3::jsonb)::text", connection);
        cmd.Parameters.AddWithValue(database.Manifest.CatalogId);
        cmd.Parameters.AddWithValue(requestId);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(body, Json));
        return ParseJson((string)(await cmd.ExecuteScalarAsync(ct))!);
    }

    internal (Guid CatalogId, Guid RevisionId) ResolveWriteReference(Guid? refCat, Guid? refRev)
    {
        if (refCat.HasValue != refRev.HasValue)
            throw new MarketDataException("iso_ftr_input", "Supply both isoReferenceCatalogId and isoReferenceRevisionId, or leave both empty.");
        return (refCat ?? database.Manifest.ReferenceCatalogId, refRev ?? database.Manifest.ReferenceRevisionId);
    }

    internal static void RequireGuid(Guid id, string code, string message)
    {
        if (id == Guid.Empty) throw new MarketDataException(code, message);
    }

    internal static DateTimeOffset ParseTradeDateUtc(string? value)
    {
        var d = ParseDate(value, "iso_ftr_input");
        return new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
    }

    internal static DateOnly ParseDate(string? value, string code)
    {
        if (string.IsNullOrWhiteSpace(value) || !DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new MarketDataException(code, "Supply an explicit yyyy-MM-dd calendar date.");
        return d;
    }

    internal static DateTimeOffset ParseUtcInstant(string? value, string code)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !System.Text.RegularExpressions.Regex.IsMatch(value.Trim(), @"(?:Z|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])$", System.Text.RegularExpressions.RegexOptions.CultureInvariant) ||
            !DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            throw new MarketDataException(code, "Supply an explicit ISO-8601 UTC timestamp with timezone offset.");
        return dto.ToUniversalTime();
    }

    internal static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    internal static JsonElement ParseJson(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
}
