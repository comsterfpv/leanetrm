using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenEtrm.Api;
using OpenEtrm.Api.Connectors;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Connectors;
using OpenEtrm.MarketData.Power;

static class ExchangeConnectorAdapterChecks
{
    public static async Task Run()
    {
        var rev = new ReferenceRevision(Guid.NewGuid(), Guid.NewGuid());
        var usd = new ReferenceKey(rev, "usd");
        var mwh = new ReferenceKey(rev, "power_mwh");
        var powerUnit = new PriceUnit(usd, mwh, ExactDecimal.Parse("1"));
        var fromUtc = DateTimeOffset.Parse("2040-11-15T12:00:00Z");
        var throughUtc = DateTimeOffset.Parse("2040-11-15T20:00:00Z");
        var bizDate = new DateOnly(2040, 11, 15);

        await CheckCmeStpTradeCapture(fromUtc, throughUtc);
        await CheckIceFixTradeCapture(fromUtc, throughUtc);
        await CheckBrokerDropCopy(fromUtc, throughUtc);
        await CheckSettlementConnectors(bizDate);
        await CheckUnifiedIsoIntervalConnector(powerUnit);
        await CheckUnifiedReferenceConnectors();
        await CheckClearingStatements(bizDate);
        CheckRetainedDocumentParsers(bizDate);
        await CheckRegionalMarketIntake(bizDate);

        Console.WriteLine("PASS exchange connector adapters: CME STP FIXML, ICE FIX 4.4, broker drop-copy, settlements, regional intake (AECO/NBP/TTF/EEX/EPEX DST), ISO intervals, reference capture, clearing statements and retained-file parsers");
    }

    static async Task CheckCmeStpTradeCapture(DateTimeOffset fromUtc, DateTimeOffset throughUtc)
    {
        var proxySettings = new ExchangeApiConnectionSettings(
            "http://127.0.0.1/synthetic/cme-stp", "synthetic-cme-client", "super-secret-cme-value",
            AllowSyntheticLoopback: true, MaximumResponseBytes: 1024 * 1024);
        Require(!proxySettings.ToString().Contains("super-secret-cme-value", StringComparison.Ordinal), "settings ToString hides secrets");

        // Live mode must refuse plain HTTP, H11/Finding-3 loopback variants (localhost, IPv4-mapped IPv6, 0.0.0.0, localhost., *.localhost), and L1 colons in BasicAuth client id.
        using (var dummy = new HttpClient(new SyntheticCmeStpProxyHandler()))
        {
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(dummy, proxySettings with { AllowSyntheticLoopback = false }).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_configuration");
            foreach (var badUrl in new[] { "https://localhost:8443/stp", "https://[::ffff:127.0.0.1]/stp", "https://0.0.0.0/stp", "https://[::]/stp", "https://localhost./stp", "https://sub.localhost/stp" })
            {
                await RefusedAsync(() => new CmeStpTradeCaptureAdapter(dummy,
                    new(badUrl, "c", "s", AllowSyntheticLoopback: false, 1024 * 1024)).FetchExecutionsAsync(
                    new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_configuration");
            }
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(dummy,
                proxySettings with { ClientId = "bad:id" }).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_configuration");
        }

        using var http = new HttpClient(new SyntheticCmeStpProxyHandler());
        var adapter = new CmeStpTradeCaptureAdapter(http, proxySettings);
        Require(adapter.Descriptor.ProvenanceKind == ConnectorProvenanceKind.SyntheticProxy, "loopback adapter reports synthetic provenance");

        var batch = await ExchangeConnectors.FetchExecutionsAsync(adapter, new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None);
        Require(batch.Receipt.ProvenanceKind == ConnectorProvenanceKind.SyntheticProxy && !batch.Receipt.TradingEnabled, "receipt provenance and non-trading flag enforced");
        Require(batch.Executions.Length == 3 && batch.Complete, "CME STP proxy returned 3 synthetic executions (future, option, amendment)");
        Require(batch.Executions.Any(e => e.InstrumentKind == ExecutionInstrumentKind.Future && e.ProductCode == "SYN_NG" && e.ExecutionPrice == ExactDecimal.Parse("3.250")), "CME STP future parsed");
        Require(batch.Executions.Any(e => e.InstrumentKind == ExecutionInstrumentKind.FuturesOption && e.OptionRight == ExecutionOptionRight.Call && e.StrikePrice == ExactDecimal.Parse("3.50")), "CME STP option parsed");
        Require(!JsonSerializer.Serialize(batch.Receipt).Contains("super-secret-cme-value", StringComparison.Ordinal), "receipt leaks no secrets");

        // H1 end-to-end: synthetic CME batch contains Rev 1 + Rev 2 of CME-SYNTH-1001; classifier marks Rev 2 as RevisionUpdate!
        var classified = TradeCaptureReconciler.Classify([], batch.Executions);
        Require(classified[0].Outcome == TradeCaptureIntakeOutcome.NewExecution &&
                classified[1].Outcome == TradeCaptureIntakeOutcome.NewExecution &&
                classified[2].Outcome == TradeCaptureIntakeOutcome.RevisionUpdate,
            "H1: CME STP batch classifies in-batch Rev 2 amendment as RevisionUpdate");

        // XXE / DTD injection in XML MUST be rejected!
        const string xxeXml = """<?xml version="1.0"?><!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///etc/passwd">]><FIXML><Batch Complete="true"><TrdCaptRpt TrdID="X" ExecID="X"/></Batch></FIXML>""";
        using (var xxeHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, xxeXml, "application/xml")))
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(xxeHttp, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        // Finding 2 regressions: FIXML ack/error elements, mixed Batch+sibling, and omitted Complete attribute all fail closed!
        foreach (var badFixml in new[]
        {
            """<FIXML Complete="true"><TrdCaptRptReqAck ReqStat="2"/></FIXML>""",
            """<FIXML><Batch Complete="true"/><TrdCaptRpt ExecID="E1"/></FIXML>""",
            """<FIXML><Batch></Batch></FIXML>"""
        })
        {
            using var h = new HttpClient(new StaticHandler(HttpStatusCode.OK, badFixml, "application/xml"));
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(h, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");
        }

        // M1 & H5 & H7 regressions: duplicate RptSide, duplicate Pty role R=4, date-only TxnTm, missing PxUOM all fail closed with connector_response!
        const string dupSideXml = """<FIXML><Batch Complete="true"><TrdCaptRpt ExecID="E1" Rev="1" TransTyp="0" TrdDt="2040-11-15" TxnTm="2040-11-15T14:15:00Z" LastQty="1" LastPx="3.0" Ccy="USD" PxUOM="MMBtu" ClrHouse="CME_CLEARING"><Instrmt Sym="SYN_NG" ID="C1" Exch="NYMEX" SecTyp="FUT" MMY="204012"/><RptSide Side="1" Acct="ACCT-01"><Pty ID="F1" R="4"/></RptSide><RptSide Side="2" Acct="ACCT-01"><Pty ID="F1" R="4"/></RptSide></TrdCaptRpt></Batch></FIXML>""";
        using (var h = new HttpClient(new StaticHandler(HttpStatusCode.OK, dupSideXml, "application/xml")))
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(h, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        const string dateOnlyTxnXml = """<FIXML><Batch Complete="true"><TrdCaptRpt ExecID="E1" Rev="1" TransTyp="0" TrdDt="2040-11-15" TxnTm="2040-11-15" LastQty="1" LastPx="3.0" Ccy="USD" PxUOM="MMBtu" ClrHouse="CME_CLEARING"><Instrmt Sym="SYN_NG" ID="C1" Exch="NYMEX" SecTyp="FUT" MMY="204012"/><RptSide Side="1" Acct="ACCT-01"><Pty ID="F1" R="4"/></RptSide></TrdCaptRpt></Batch></FIXML>""";
        using (var h = new HttpClient(new StaticHandler(HttpStatusCode.OK, dateOnlyTxnXml, "application/xml")))
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(h, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        const string missingUomXml = """<FIXML><Batch Complete="true"><TrdCaptRpt ExecID="E1" Rev="1" TransTyp="0" TrdDt="2040-11-15" TxnTm="2040-11-15T14:15:00Z" LastQty="1" LastPx="3.0" Ccy="USD" ClrHouse="CME_CLEARING"><Instrmt Sym="SYN_NG" ID="C1" Exch="NYMEX" SecTyp="FUT" MMY="204012"/><RptSide Side="1" Acct="ACCT-01"><Pty ID="F1" R="4"/></RptSide></TrdCaptRpt></Batch></FIXML>""";
        using (var h = new HttpClient(new StaticHandler(HttpStatusCode.OK, missingUomXml, "application/xml")))
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(h, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        // Out-of-scope account returned by venue MUST be refused rather than silently ingested.
        await RefusedAsync(() => adapter.FetchExecutionsAsync(
            new(Guid.NewGuid(), "NYMEX", "DIFFERENT-ACCT", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        // Official-mode adapter MUST refuse a response carrying X-OpenEtrm-Synthetic-Proxy header OR redirected to loopback!
        var liveHttpsSettings = new ExchangeApiConnectionSettings("https://stp.api.example.invalid", "c", "s", AllowSyntheticLoopback: false, 1024 * 1024);
        using (var spoofHttp = new HttpClient(new SyntheticCmeStpProxyHandler()))
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(spoofHttp, liveHttpsSettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_proxy_not_permitted");
        using (var redirectHttp = new HttpClient(new RedirectUriHandler(new Uri("http://127.0.0.1/spoof"), """<FIXML><Batch Complete="true"/></FIXML>""")))
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(redirectHttp, liveHttpsSettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_proxy_not_permitted");

        // HTTP 403 maps to connector_entitlement without leaking raw response body; HTTP 204 and 206 Partial Content refuse with connector_unavailable.
        using (var deniedHttp = new HttpClient(new StaticHandler(HttpStatusCode.Forbidden, "SECRET_VENDOR_TRACE_123", "text/plain")))
        {
            try
            {
                await new CmeStpTradeCaptureAdapter(deniedHttp, proxySettings).FetchExecutionsAsync(
                    new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None);
                throw new Exception("Expected entitlement refusal");
            }
            catch (MarketDataException e) when (e.Code == "connector_entitlement")
            {
                Require(!e.Message.Contains("SECRET_VENDOR_TRACE_123", StringComparison.Ordinal), "raw provider error body never leaked");
            }
        }
        foreach (var badStatus in new[] { HttpStatusCode.NoContent, HttpStatusCode.PartialContent })
        {
            using var statusHttp = new HttpClient(new StaticHandler(badStatus, """<FIXML><Batch Complete="true"/></FIXML>""", "application/xml"));
            await RefusedAsync(() => new CmeStpTradeCaptureAdapter(statusHttp, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "NYMEX", "ACCT-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_unavailable");
        }
    }

    static async Task CheckIceFixTradeCapture(DateTimeOffset fromUtc, DateTimeOffset throughUtc)
    {
        var proxySettings = new ExchangeApiConnectionSettings(
            "http://127.0.0.1/synthetic/ice-tc", "synthetic-ice-user", "super-secret-ice-value",
            AllowSyntheticLoopback: true, MaximumResponseBytes: 1024 * 1024);

        using var http = new HttpClient(new SyntheticIceTradeCaptureProxyHandler());
        var adapter = new IceTradeCaptureAdapter(http, proxySettings);
        var batch = await ExchangeConnectors.FetchExecutionsAsync(adapter, new(Guid.NewGuid(), "IFED", "ACCT-ICE-01", fromUtc, throughUtc, null, 100), CancellationToken.None);
        Require(batch.Receipt.ProvenanceKind == ConnectorProvenanceKind.SyntheticProxy, "ICE proxy provenance");
        Require(batch.Executions.Length == 2, "ICE FIX 4.4 proxy returned 2 executions");
        Require(batch.Executions[0].ExchangeCode == "IFED" && batch.Executions[0].ClearingHouseCode == "ICE_CLEAR_EUROPE", "Finding 9: ICE IFED with explicit 9002=ICE_CLEAR_EUROPE parses cleanly");
        Require(batch.Executions[1].InstrumentKind == ExecutionInstrumentKind.FuturesOption && batch.Executions[1].OptionRight == ExecutionOptionRight.Put, "ICE FIX option parsed");

        // Finding 9 regression: missing explicit tag 9002 fails closed instead of silently defaulting clearing house!
        var noClearerFrame = SyntheticIceTradeCaptureProxyHandler.BuildFix44TradeCaptureFrame(
            "ICE-EX-98", "TR-98", "0", "20401115", "20401115-15:00:00.000", "SYN_H", "IFED", "FUT", "204012",
            null, null, "1", "10", "3.150", "USD", "ACCT-ICE-01", "FCM-ICE", "O", clearingHouse: null);
        RefusedSync(() => IceTradeCaptureAdapter.ParseFix44Frame(noClearerFrame, new string('a', 64)), "connector_response");

        // H6 regression: ICE FIX batch intake refuses non-null pagination cursor instead of silently ignoring it.
        await RefusedAsync(() => adapter.FetchExecutionsAsync(
            new(Guid.NewGuid(), "IFED", "ACCT-ICE-01", fromUtc, throughUtc, "cursor-2", 100), CancellationToken.None), "connector_query");

        // Idempotent replay classification works seamlessly on FIX executions.
        var replay = TradeCaptureReconciler.Classify(batch.Executions, batch.Executions);
        Require(replay.All(r => r.Outcome == TradeCaptureIntakeOutcome.IdempotentDuplicate), "ICE FIX replay is idempotent");

        // Tampered FIX checksum, wrong msg type, M5 empty body, M5 leading-zero tag and moved 35=AE all fail closed.
        var validFrame = SyntheticIceTradeCaptureProxyHandler.BuildFix44TradeCaptureFrame(
            "ICE-EX-99", "TR-99", "0", "20401115", "20401115-15:00:00.000", "SYN_H", "IFED", "FUT", "204012",
            null, null, "1", "10", "3.150", "USD", "ACCT-ICE-01", "FCM-ICE", "O");
        var badChecksum = validFrame[..^4] + "999\u0001";
        using (var badHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, badChecksum, "text/plain")))
            await RefusedAsync(() => new IceTradeCaptureAdapter(badHttp, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "IFED", "ACCT-ICE-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        var wrongMsgType = validFrame.Replace("\u000135=AE\u0001", "\u000135=D\u0001");
        using (var wrongTypeHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, wrongMsgType, "text/plain")))
            await RefusedAsync(() => new IceTradeCaptureAdapter(wrongTypeHttp, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "IFED", "ACCT-ICE-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        using (var emptyHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, "", "text/plain")))
            await RefusedAsync(() => new IceTradeCaptureAdapter(emptyHttp, proxySettings).FetchExecutionsAsync(
                new(Guid.NewGuid(), "IFED", "ACCT-ICE-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        // M5: Leading zero on tag 0017 or tag 0 fails closed even with valid BodyLength & CheckSum.
        var leadingZeroBody = "35=AE\u00010017=X\u0001";
        var leadingZeroHeader = $"8=FIX.4.4\u00019={Encoding.UTF8.GetByteCount(leadingZeroBody)}\u0001{leadingZeroBody}";
        var sum = Encoding.UTF8.GetBytes(leadingZeroHeader).Aggregate(0, (a, b) => (a + b) & 0xFF);
        var leadingZeroFrame = $"{leadingZeroHeader}10={sum:D3}\u0001";
        RefusedSync(() => IceTradeCaptureAdapter.ParseFix44Frame(leadingZeroFrame, new string('a', 64)), "connector_response");
    }

    static async Task CheckBrokerDropCopy(DateTimeOffset fromUtc, DateTimeOffset throughUtc)
    {
        var settings = new ExchangeApiConnectionSettings(
            "http://127.0.0.1/synthetic/broker-dc", "broker-key", "broker-secret",
            AllowSyntheticLoopback: true, MaximumResponseBytes: 1024 * 1024);

        // L1: Null provider code throws structured connector_configuration rather than NullReferenceException.
        using (var dummy = new HttpClient(new SyntheticBrokerDropCopyProxyHandler()))
            RefusedSync(() => new BrokerDropCopyTradeCaptureAdapter(dummy, settings, null!), "connector_configuration");

        using var http = new HttpClient(new SyntheticBrokerDropCopyProxyHandler());
        var adapter = new BrokerDropCopyTradeCaptureAdapter(http, settings, "SYNTH_BROKER");
        var batch = await ExchangeConnectors.FetchExecutionsAsync(adapter, new(Guid.NewGuid(), "SYNTH_EEX", "ACCT-EU-01", fromUtc, throughUtc, null, 100), CancellationToken.None);
        Require(batch.Executions.Length == 1 && batch.Executions[0].CurrencyCode == "EUR" && batch.Executions[0].ExchangeCode == "SYNTH_EEX", "generic broker drop-copy supports arbitrary venues");

        // H6 regression: cursor is forwarded in request URL and changes InputSha256!
        Uri? capturedUri = null;
        using var captureHttp = new HttpClient(new CaptureUriHandler(uri => capturedUri = uri, new SyntheticBrokerDropCopyProxyHandler()));
        var reqId = Guid.NewGuid();
        var b1 = await new BrokerDropCopyTradeCaptureAdapter(captureHttp, settings, "SYNTH_BROKER")
            .FetchExecutionsAsync(new(reqId, "SYNTH_EEX", "ACCT-EU-01", fromUtc, throughUtc, null, 100), CancellationToken.None);
        var b2 = await new BrokerDropCopyTradeCaptureAdapter(captureHttp, settings, "SYNTH_BROKER")
            .FetchExecutionsAsync(new(reqId, "SYNTH_EEX", "ACCT-EU-01", fromUtc, throughUtc, "page-2", 100), CancellationToken.None);
        Require(capturedUri is not null && capturedUri.Query.Contains("cursor=page-2", StringComparison.Ordinal), "H6: broker drop-copy forwards pagination cursor");
        Require(b1.Receipt.InputSha256 != b2.Receipt.InputSha256, "H6: broker drop-copy cursor enters InputSha256");

        // Duplicate JSON keys and H7 string/malformed revisionNumber fail closed!
        const string dupJson = "{\"complete\":true,\"complete\":false,\"executions\":[]}";
        using (var dupHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, dupJson, "application/json")))
            await RefusedAsync(() => new BrokerDropCopyTradeCaptureAdapter(dupHttp, settings, "SYNTH_BROKER").FetchExecutionsAsync(
                new(Guid.NewGuid(), "SYNTH_EEX", "ACCT-EU-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");

        const string badRevJson = "{\"complete\":true,\"executions\":[{\"executionId\":\"E1\",\"revisionNumber\":\"2\",\"tradeDate\":\"2040-11-15\",\"executedAtUtc\":\"2040-11-15T16:00:00Z\",\"exchangeCode\":\"SYNTH_EEX\",\"clearingHouseCode\":\"SYNTH_ECC\",\"instrumentKind\":\"Future\",\"productCode\":\"P\",\"contractCode\":\"C\",\"maturityPeriod\":\"2040-12\",\"side\":\"Buy\",\"quantityLots\":\"1\",\"executionPrice\":\"1\",\"currencyCode\":\"EUR\",\"priceUnitCode\":\"MWh\",\"accountCode\":\"ACCT-EU-01\",\"clearingFirmCode\":\"F\",\"status\":\"New\"}]}";
        using (var badRevHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, badRevJson, "application/json")))
            await RefusedAsync(() => new BrokerDropCopyTradeCaptureAdapter(badRevHttp, settings, "SYNTH_BROKER").FetchExecutionsAsync(
                new(Guid.NewGuid(), "SYNTH_EEX", "ACCT-EU-01", fromUtc, throughUtc, null, 100), CancellationToken.None), "connector_response");
    }

    static async Task CheckSettlementConnectors(DateOnly bizDate)
    {
        var cmeSettings = new ExchangeApiConnectionSettings("http://127.0.0.1/synthetic/cme-settle", "k", "s", true, 1024 * 1024);
        using var cmeHttp = new HttpClient(new SyntheticCmeSettlementProxyHandler());
        var cmeBatch = await ExchangeConnectors.FetchSettlementsAsync(new CmeSettlementPriceAdapter(cmeHttp, cmeSettings),
            new(Guid.NewGuid(), "NYMEX", bizDate, ObservationRole.DailySettlement, ["SYN_NG", "SYN_CL"], 100), CancellationToken.None);
        Require(cmeBatch.Prices.Length == 2 && cmeBatch.Prices.All(p => p.ObservedAtUtc is null && p.Role == ObservationRole.DailySettlement),
            "CME settlement proxy retains date-only prices without inventing timestamps");

        // H5 regression: date-only string in observedAtUtc refuses instead of inventing midnight UTC!
        const string badObsJson = "{\"settlements\":[{\"exchangeCode\":\"NYMEX\",\"productCode\":\"SYN_NG\",\"contractCode\":\"SYN_NG_204012\",\"maturityPeriod\":\"2040-12\",\"instrumentKind\":\"Future\",\"businessDate\":\"2040-11-15\",\"observedAtUtc\":\"2040-11-15\",\"role\":\"DailySettlement\",\"publicationState\":\"Final\",\"revisionNumber\":1,\"price\":\"3.275\",\"currencyCode\":\"USD\",\"quoteUnitCode\":\"MMBtu\"}]}";
        using (var badObsHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, badObsJson, "application/json")))
            await RefusedAsync(() => new CmeSettlementPriceAdapter(badObsHttp, cmeSettings).FetchSettlementsAsync(
                new(Guid.NewGuid(), "NYMEX", bizDate, ObservationRole.DailySettlement, ["SYN_NG"], 100), CancellationToken.None), "connector_response");

        var iceSettings = new ExchangeApiConnectionSettings("http://127.0.0.1/synthetic/ice-settle", "k", "s", true, 1024 * 1024);
        using var iceHttp = new HttpClient(new SyntheticIceSettlementProxyHandler());
        var iceBatch = await ExchangeConnectors.FetchSettlementsAsync(new IceSettlementPriceAdapter(iceHttp, iceSettings),
            new(Guid.NewGuid(), "IFED", bizDate, ObservationRole.FinalContractSettlement, ["SYN_H"], 100), CancellationToken.None);
        Require(iceBatch.Prices.Length == 1 && iceBatch.Prices[0].Role == ObservationRole.FinalContractSettlement && iceBatch.Prices[0].Price == ExactDecimal.Parse("3.185"),
            "ICE settlement proxy returns exact final settlement");
    }

    static async Task CheckUnifiedIsoIntervalConnector(PriceUnit powerUnit)
    {
        var loopbackProvider = new PowerProviderSettings("PJM", "https://127.0.0.1/api", "synthetic-key", 4, null, null, null, null, null);
        var remoteProvider = new PowerProviderSettings("PJM", "https://example.invalid/api", "synthetic-key", 4, null, null, null, null, null);
        var ercotBadToken = new PowerProviderSettings("ERCOT", "https://api.ercot.example.invalid/api", "synthetic-key", 4, "https://[::ffff:127.0.0.1]/token", "cid", "scope", "acct", "sec");
        var hourly = Enumerable.Range(0, 24).Select(h => new { pnode_id = 51288, datetime_beginning_utc = $"2040-11-02T{h:D2}:00:00", total_lmp_da = "28.5", version_nbr = 1 }).ToArray();
        var payload = JsonSerializer.Serialize(new { totalRows = 24, items = hourly });
        using var http = new HttpClient(new StaticHandler(HttpStatusCode.OK, payload, "application/json"));

        // H11 & Finding 3: Rejects OperatorRetainedFile, non-loopback in SyntheticProxy mode, loopback BaseUrl or loopback TokenUrl in OfficialExchangeApi mode.
        RefusedSync(() => new IsoPowerIntervalConnector(http, () => Task.CompletedTask, loopbackProvider, 50, 100000, ConnectorProvenanceKind.OperatorRetainedFile), "connector_configuration");
        RefusedSync(() => new IsoPowerIntervalConnector(http, () => Task.CompletedTask, remoteProvider, 50, 100000, ConnectorProvenanceKind.SyntheticProxy), "connector_configuration");
        RefusedSync(() => new IsoPowerIntervalConnector(http, () => Task.CompletedTask, loopbackProvider, 50, 100000, ConnectorProvenanceKind.OfficialExchangeApi), "connector_configuration");
        RefusedSync(() => new IsoPowerIntervalConnector(http, () => Task.CompletedTask, ercotBadToken, 50, 100000, ConnectorProvenanceKind.OfficialExchangeApi), "connector_configuration");

        var connector = new IsoPowerIntervalConnector(http, () => Task.CompletedTask, loopbackProvider, 50, 100000, ConnectorProvenanceKind.SyntheticProxy);
        var query = new IntervalPriceQuery(Guid.NewGuid(), "PJM", "da_hrl_lmps", "DA", "51288", 60,
            new DateOnly(2040, 11, 2), new DateOnly(2040, 11, 2), PowerClock.Capture(TimeZoneInfo.Utc), powerUnit);
        var batch = await ExchangeConnectors.FetchIntervalsAsync(connector, query, CancellationToken.None);
        Require(batch.Intervals.Length == 24 && batch.Intervals[0].Price.Value == ExactDecimal.Parse("28.5") &&
                !batch.Receipt.TradingEnabled && batch.Receipt.Documents.IsEmpty,
            "unified ISO interval connector wraps PowerPriceClient cleanly without fabricating 0-byte evidence docs");
    }

    static async Task CheckUnifiedReferenceConnectors()
    {
        var cmeSettings = new CmeReferenceSettings("synthetic-client", "synthetic-secret", 2, 20, 1, 100000, 1000000);
        var cmePage = JsonSerializer.Serialize(new
        {
            _embedded = new { products = new[] { new { productGuid = "SYN_P1", productName = "Synthetic Gas", securityType = "FUT", exchangeClearing = "NYMEX" } } },
            _metadata = new { number = 0, size = 2, totalElements = 1, totalPages = 1 },
            _links = new { }
        });
        using var cmeHttp = new HttpClient(new CmeAuthAndPayloadHandler(cmePage));
        RefusedSync(() => new CmeReferenceDataConnector(cmeHttp, cmeSettings, ConnectorProvenanceKind.OperatorRetainedFile), "connector_configuration");
        RefusedSync(() => new CmeReferenceDataConnector(cmeHttp, cmeSettings, ConnectorProvenanceKind.SyntheticProxy), "connector_configuration");
        IReferenceDataConnector cmeRef = new CmeReferenceDataConnector(cmeHttp, cmeSettings, ConnectorProvenanceKind.OfficialExchangeApi);
        var cmeRes = await ExchangeConnectors.CaptureReferenceAsync(cmeRef, new(Guid.NewGuid(), "products", []), CancellationToken.None);
        Require(cmeRes.Items.Length == 1 && cmeRes.State == "unqualified" && !cmeRes.PointInTimeSnapshot && !cmeRes.Receipt.TradingEnabled,
            "CME reference connector wraps CmeReferenceCapture cleanly");
        await RefusedAsync(() => cmeRef.CaptureAsync(new(Guid.NewGuid(), "products", [new("NYMEX", "SYN_P1")]), CancellationToken.None), "connector_query");

        // Finding 3: CME Reference Data API refuses spoofed X-OpenEtrm-Synthetic-Proxy header!
        using var spoofCmeHttp = new HttpClient(new CmeAuthAndPayloadHandler(cmePage, addSyntheticHeader: true));
        await RefusedAsync(() => ExchangeConnectors.CaptureReferenceAsync(
            new CmeReferenceDataConnector(spoofCmeHttp, cmeSettings, ConnectorProvenanceKind.OfficialExchangeApi),
            new(Guid.NewGuid(), "products", []), CancellationToken.None), "connector_proxy_not_permitted");

        if (!OperatingSystem.IsWindows())
        {
            var dir = Directory.CreateTempSubdirectory("openetrm-unified-ice-ref-");
            try
            {
                const string csv = "\"CONTRACT SYMBOL\",\"FTD\",\"LTD\",\"FND\",\"LND\",\"FDD\",\"LDD\",\"FSD\"\r\n\"=\"\"Nov40\"\"\",\"10/02/2040\",\"11/30/2040\",\"\",\"\",\"\",\"\",\"12/04/2040\",\r\n";
                var csvPath = Path.Combine(dir.FullName, "expiry.csv");
                await File.WriteAllTextAsync(csvPath, csv);
                var hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(csvPath)));
                var selection = new IceReferenceSelection(10000, 10000,
                    [new("123456", "IFED", "expiry_csv", csvPath, "https://www.ice.com/api/productguide/spec/123456/expiry/csv", DateTimeOffset.UtcNow.AddMinutes(-1), hash)]);
                IReferenceDataConnector iceRef = new IceReferenceDataConnector(selection);
                var iceRes = await ExchangeConnectors.CaptureReferenceAsync(iceRef, new(Guid.NewGuid(), "website_downloads", [new("IFED", "123456")]), CancellationToken.None);
                Require(iceRes.Items.Length == 1 && iceRes.State == "unqualified" && iceRes.Receipt.ProvenanceKind == ConnectorProvenanceKind.OperatorRetainedFile,
                    "ICE reference connector wraps IceReferenceCapture cleanly");
                await RefusedAsync(() => iceRef.CaptureAsync(new(Guid.NewGuid(), "website_downloads", [new("IFED", "999999")]), CancellationToken.None), "connector_query");
            }
            finally { dir.Delete(true); }
        }
    }

    static async Task CheckClearingStatements(DateOnly bizDate)
    {
        var cmeSettings = new ExchangeApiConnectionSettings("http://127.0.0.1/synthetic/cme-clear", "k", "s", true, 1024 * 1024);
        using var cmeHttp = new HttpClient(new SyntheticCmeClearingStatementProxyHandler());
        var cmeStmtBatch = await ExchangeConnectors.FetchStatementsAsync(new CmeClearingStatementAdapter(cmeHttp, cmeSettings),
            new(Guid.NewGuid(), "CME_CLEARING", "FCM-01", "ACCT-01", bizDate, 10), CancellationToken.None);
        Require(cmeStmtBatch.Statements.Length == 1 && cmeStmtBatch.Statements[0].ClearingHouseCode == "CME_CLEARING", "CME clearing statement fetched");

        // M1 regression: non-object entry in positions array fails closed with connector_response rather than InvalidOperationException.
        const string badPosJson = "{\"statements\":[{\"statementId\":\"S1\",\"revisionNumber\":1,\"clearingHouseCode\":\"CME_CLEARING\",\"clearingFirmCode\":\"FCM-01\",\"accountCode\":\"ACCT-01\",\"accountClass\":\"CustomerSegregated\",\"businessDate\":\"2040-11-15\",\"asOfUtc\":\"2040-11-15T22:00:00Z\",\"sourceVersion\":\"1.0\",\"positions\":[null],\"requirements\":[]}]}";
        using (var badPosHttp = new HttpClient(new StaticHandler(HttpStatusCode.OK, badPosJson, "application/json")))
            await RefusedAsync(() => new CmeClearingStatementAdapter(badPosHttp, cmeSettings).FetchStatementsAsync(
                new(Guid.NewGuid(), "CME_CLEARING", "FCM-01", "ACCT-01", bizDate, 10), CancellationToken.None), "connector_response");

        var iceSettings = new ExchangeApiConnectionSettings("http://127.0.0.1/synthetic/ice-clear", "k", "s", true, 1024 * 1024);
        using var iceHttp = new HttpClient(new SyntheticIceClearingStatementProxyHandler());
        var iceStmtBatch = await ExchangeConnectors.FetchStatementsAsync(new IceClearingStatementAdapter(iceHttp, iceSettings),
            new(Guid.NewGuid(), "ICE_CLEAR_US", "FCM-02", "ACCT-ICE-01", bizDate, 10), CancellationToken.None);
        Require(iceStmtBatch.Statements.Length == 1 && iceStmtBatch.Statements[0].ClearingHouseCode == "ICE_CLEAR_US", "ICE clearing statement fetched");

        var stmt = cmeStmtBatch.Statements[0];
        var exactMatch = ClearingStatementReconciler.Reconcile(stmt, "CME_CLEARING", "FCM-01", "ACCT-01",
            stmt.AccountClass, bizDate, stmt.Positions, stmt.Requirements);
        Require(exactMatch.Status == ClearingReconciliationStatus.Matched, "identical clearing statement reconciles as Matched");
    }

    static void CheckRetainedDocumentParsers(DateOnly bizDate)
    {
        var dateIso = bizDate.ToString("yyyy-MM-dd");
        var dateCompact = bizDate.ToString("yyyyMMdd");

        // 1. Retained Settlements JSON
        var settleJson = $$"""
        {
          "settlements": [
            {
              "exchangeCode": "NYMEX",
              "productCode": "SYN_NG",
              "contractCode": "SYN_NG_204012",
              "maturityPeriod": "2040-12",
              "instrumentKind": "Future",
              "businessDate": "{{dateIso}}",
              "observedAtUtc": "{{dateIso}}T16:00:00Z",
              "role": "DailySettlement",
              "publicationState": "Final",
              "revisionNumber": 1,
              "price": "3.285",
              "currencyCode": "USD",
              "quoteUnitCode": "MMBtu",
              "quoteMultiplier": "1"
            }
          ]
        }
        """;
        var settleBatch = ExchangeSettlementFeedClient.ParseRetainedDocument(
            Guid.NewGuid(), "CME", "operator_retained_settlements", "cme-settle.json", settleJson);
        Require(settleBatch.Receipt.ProvenanceKind == ConnectorProvenanceKind.OperatorRetainedFile, "retained settlement provenance");
        Require(!settleBatch.Receipt.TradingEnabled, "retained settlement tradingEnabled=false");
        Require(settleBatch.Receipt.Documents[0].SourceUri == "operator-file://cme-settle.json", "retained settlement source URI");
        Require(settleBatch.Prices.Length == 1 && settleBatch.Prices[0].Price == ExactDecimal.Parse("3.285") && settleBatch.Prices[0].QuoteMultiplier == ExactDecimal.Parse("1"), "retained settlement exact price and multiplier");

        // 2. Retained Clearing Statement JSON
        var stmtJson = $$"""
        {
          "statements": [
            {
              "statementId": "STMT-RET-01",
              "revisionNumber": 1,
              "clearingHouseCode": "CME_CLEARING",
              "clearingFirmCode": "FCM-01",
              "accountCode": "ACCT-01",
              "accountClass": "CustomerSegregated",
              "businessDate": "{{dateIso}}",
              "asOfUtc": "{{dateIso}}T22:00:00Z",
              "sourceVersion": "operator_upload_v1",
              "positions": [
                {
                  "exchangeCode": "NYMEX",
                  "productCode": "SYN_NG",
                  "contractCode": "SYN_NG_204012",
                  "maturityPeriod": "2040-12",
                  "instrumentKind": "Future",
                  "longLots": "10",
                  "shortLots": "0",
                  "settlementPrice": "3.285",
                  "currencyCode": "USD",
                  "variationMarginAmount": "1200.00"
                }
              ],
              "requirements": [
                { "component": "InitialMargin", "currencyCode": "USD", "amount": "15000.00", "methodCode": "SPAN" }
              ]
            }
          ]
        }
        """;
        var stmtBatch = ClearingStatementFeedClient.ParseRetainedDocument(
            Guid.NewGuid(), "CME", "operator_retained_clearing_statements", "cme-stmt.json", stmtJson);
        Require(stmtBatch.Receipt.ProvenanceKind == ConnectorProvenanceKind.OperatorRetainedFile, "retained statement provenance");
        Require(stmtBatch.Statements.Length == 1 && stmtBatch.Statements[0].StatementId == "STMT-RET-01", "retained statement parsed");

        // 3. Retained CME FIXML XML
        var fixml = $"""
        <FIXML>
          <Batch Complete="true">
            <TrdCaptRpt ExecID="RET-CME-01" Rev="1" TransTyp="0" TrdDt="{dateIso}" TxnTm="{dateIso}T14:15:00Z" LastQty="5" LastPx="3.260" Ccy="USD" PxUOM="MMBtu" ClrHouse="CME_CLEARING">
              <Instrmt Sym="SYN_NG" ID="SYN_NG_204012" Exch="NYMEX" SecTyp="FUT" MMY="204012" />
              <RptSide Side="1" Acct="ACCT-01" PosEfct="O">
                <Pty ID="FCM-01" R="4" />
              </RptSide>
            </TrdCaptRpt>
          </Batch>
        </FIXML>
        """;
        var cmeStp = CmeStpTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "cme-stp.xml", fixml);
        Require(cmeStp.Receipt.ProvenanceKind == ConnectorProvenanceKind.OperatorRetainedFile, "retained CME FIXML provenance");
        Require(cmeStp.Executions.Length == 1 && cmeStp.Executions[0].ExecutionId == "RET-CME-01", "retained CME FIXML parsed");

        // 4. Retained ICE FIX 4.4 (SOH delimited, checksum-verified)
        var fixFrame = SyntheticIceTradeCaptureProxyHandler.BuildFix44TradeCaptureFrame(
            "RET-ICE-01", "TR-RET-01", "0", dateCompact, $"{dateCompact}-15:05:00.000",
            "SYN_H", "IFED", "FUT", "204012", null, null, "1", "6", "3.190", "USD", "ACCT-ICE-01", "FCM-02", "O");
        var iceStp = IceTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "ice-stp.fix", fixFrame);
        Require(iceStp.Receipt.ProvenanceKind == ConnectorProvenanceKind.OperatorRetainedFile, "retained ICE FIX provenance");
        Require(iceStp.Executions.Length == 1 && iceStp.Executions[0].ExecutionId == "RET-ICE-01", "retained ICE FIX parsed");

        // 5. Retained Broker JSON Drop-Copy
        var brokerJson = $$"""
        {
          "complete": true,
          "executions": [
            {
              "executionId": "RET-BRK-01",
              "revisionNumber": 1,
              "tradeDate": "{{dateIso}}",
              "executedAtUtc": "{{dateIso}}T16:00:00Z",
              "exchangeCode": "SYNTH_EEX",
              "clearingHouseCode": "SYNTH_ECC",
              "instrumentKind": "Future",
              "productCode": "SYN_DE_BASE",
              "contractCode": "SYN_DE_BASE_204012",
              "maturityPeriod": "2040-12",
              "side": "Buy",
              "quantityLots": "2",
              "executionPrice": "74.50",
              "currencyCode": "EUR",
              "priceUnitCode": "MWh",
              "quoteMultiplier": "1",
              "accountCode": "ACCT-EU-01",
              "clearingFirmCode": "FCM-09",
              "status": "New"
            }
          ]
        }
        """;
        var brkStp = BrokerDropCopyTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "BROKER", "broker-dc.json", brokerJson);
        Require(brkStp.Receipt.ProvenanceKind == ConnectorProvenanceKind.OperatorRetainedFile, "retained broker drop-copy provenance");
        Require(brkStp.Executions.Length == 1 && brkStp.Executions[0].ExecutionId == "RET-BRK-01", "retained broker drop-copy parsed");

        // Adversarial refusals: path traversal, leading dot, backslash, empty payload, oversized >1 MiB, XXE DTD, tampered FIX checksum, empty arrays.
        foreach (var badFile in new[] { "../etc/passwd", "sub/dir.json", "sub\\dir.json", ".hidden.json", "", "bad\nname.json" })
            RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "CME", "operator_retained_settlements", badFile, settleJson), "exchange_intake_input");

        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "CME", "operator_retained_settlements", "empty.json", "   "), "exchange_intake_input");
        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "CME", "operator_retained_settlements", "huge.json", new string('a', 1024 * 1024 + 8)), "connector_limit");
        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "CME", "operator_retained_settlements", "zero.json", "{\"settlements\":[]}"), "connector_response");
        RefusedSync(() => ClearingStatementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "CME", "operator_retained_clearing_statements", "zero.json", "{\"statements\":[]}"), "connector_response");
        RefusedSync(() => CmeStpTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "xxe.xml", "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><FIXML/>"), "connector_response");
        RefusedSync(() => IceTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "bad.fix", fixFrame[..^4] + "999\u0001"), "connector_response");
        RefusedSync(() => BrokerDropCopyTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "BROKER", "dup.json", "{\"complete\":true,\"complete\":false,\"executions\":[]}"), "connector_response");
        // M1 / L4 regressions: incomplete retained batches, leading-zero FIXML Rev, numeric enum coercion, lone UTF-16 surrogates.
        RefusedSync(() => CmeStpTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "partial.xml", fixml.Replace("Complete=\"true\"", "Complete=\"false\"")), "connector_response");
        RefusedSync(() => CmeStpTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "leadzero.xml", fixml.Replace("Rev=\"1\"", "Rev=\"01\"")), "connector_response");
        RefusedSync(() => BrokerDropCopyTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "BROKER", "partial-dc.json", brokerJson.Replace("\"complete\": true", "\"complete\": false")), "connector_response");
        RefusedSync(() => BrokerDropCopyTradeCaptureAdapter.ParseRetainedDocument(Guid.NewGuid(), "BROKER", "num-enum.json", brokerJson.Replace("\"side\": \"Buy\"", "\"side\": \"1\"")), "connector_response");
        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "CME", "operator_retained_settlements", "num-enum.json", settleJson.Replace("\"role\": \"DailySettlement\"", "\"role\": \"1\"")), "connector_response");
        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "CME", "operator_retained_settlements", "surrogate.json", settleJson + "\uD800"), "connector_response");
    }

    static async Task CheckRegionalMarketIntake(DateOnly bizDate)
    {
        // 1. Regional synthetic settlement loopback proxies (AECO CAD/GJ, UK NBP GBp->GBP/therm_ec x 0.01, Dutch TTF EUR/MWh, EEX EUR/MWh).
        var ngxSettings = new ExchangeApiConnectionSettings("http://127.0.0.1/synthetic/ngx", "k", "s", true, 1024 * 1024);
        using (var ngxHttp = new HttpClient(new SyntheticRegionalSettlementProxyHandler("NGX_SYNTH")))
        {
            var batch = await ExchangeConnectors.FetchSettlementsAsync(
                new RegionalSettlementPriceAdapter(ngxHttp, ngxSettings, "NGX_SYNTH", "regional_ngx_synth"),
                new(Guid.NewGuid(), "NGX_SYNTH", bizDate, ObservationRole.DailySettlement, ["SYN_AECO"], 50), CancellationToken.None);
            Require(batch.Prices.Length == 1 && batch.Prices[0].CurrencyCode == "CAD" &&
                    batch.Prices[0].QuoteUnitCode == "GJ" && batch.Prices[0].QuoteMultiplier == ExactDecimal.Parse("1") &&
                    batch.Prices[0].Price == ExactDecimal.Parse("2.85"), "NGX AECO synthetic settlement proxy");
        }

        var iceEuSettings = new ExchangeApiConnectionSettings("http://127.0.0.1/synthetic/ice-eu", "k", "s", true, 1024 * 1024);
        using (var iceEuHttp = new HttpClient(new SyntheticRegionalSettlementProxyHandler("ICE_EU_SYNTH")))
        {
            var batch = await ExchangeConnectors.FetchSettlementsAsync(
                new RegionalSettlementPriceAdapter(iceEuHttp, iceEuSettings, "ICE_EU_SYNTH", "regional_ice_eu_synth"),
                new(Guid.NewGuid(), "ICE_EU_SYNTH", bizDate, ObservationRole.DailySettlement, ["SYN_NBP", "SYN_TTF"], 50), CancellationToken.None);
            Require(batch.Prices.Length == 2, "ICE EU synthetic proxy returned NBP and TTF");
            var nbp = batch.Prices.Single(p => p.ProductCode == "SYN_NBP");
            Require(nbp.CurrencyCode == "GBP" && nbp.QuoteUnitCode == "therm_ec" &&
                    nbp.QuoteMultiplier == ExactDecimal.Parse("0.01") && nbp.Price == ExactDecimal.Parse("82.50"),
                "ICE EU UK NBP maps GBp + 0.01 -> GBP / therm_ec x 0.01");
            var ttf = batch.Prices.Single(p => p.ProductCode == "SYN_TTF");
            Require(ttf.CurrencyCode == "EUR" && ttf.QuoteUnitCode == "MWh" &&
                    ttf.QuoteMultiplier == ExactDecimal.Parse("1") && ttf.Price == ExactDecimal.Parse("34.75"),
                "ICE EU Dutch TTF EUR/MWh x 1");
        }

        var eexSettings = new ExchangeApiConnectionSettings("http://127.0.0.1/synthetic/eex", "k", "s", true, 1024 * 1024);
        using (var eexHttp = new HttpClient(new SyntheticRegionalSettlementProxyHandler("EEX_SYNTH")))
        {
            var batch = await ExchangeConnectors.FetchSettlementsAsync(
                new RegionalSettlementPriceAdapter(eexHttp, eexSettings, "EEX_SYNTH", "regional_eex_synth"),
                new(Guid.NewGuid(), "EEX_SYNTH", bizDate, ObservationRole.DailySettlement, ["SYN_DE_BASE"], 50), CancellationToken.None);
            Require(batch.Prices.Length == 1 && batch.Prices[0].CurrencyCode == "EUR" &&
                    batch.Prices[0].QuoteUnitCode == "MWh" && batch.Prices[0].Price == ExactDecimal.Parse("78.40"),
                "EEX German power future synthetic settlement proxy");
        }

        // 2. Retained regional CSV settlements (AECO, UK NBP GBp & GBP, TTF, EEX) + strict refusals.
        var csv = """
            exchange_code,product_code,contract_code,maturity_period,instrument_kind,business_date,role,publication_state,revision_number,price,currency_code,quote_unit_code,quote_multiplier,volume,open_interest
            NGX_SYNTH,SYN_AECO,SYN_AECO_204012,2040-12,Future,2040-11-15,DailySettlement,Final,1,2.85,CAD,GJ,1,1850,24000
            ICE_EU_SYNTH,SYN_NBP,SYN_NBP_204012,2040-12,Future,2040-11-15,DailySettlement,Final,1,82.50,GBp,therm_ec,0.01,3200,45000
            ICE_EU_SYNTH,SYN_NBP,SYN_NBP_204101,2041-01,Future,2040-11-15,DailySettlement,Final,1,84.10,GBP,therm_ec,0.01,1500,22000
            ICE_EU_SYNTH,SYN_TTF,SYN_TTF_204012,2040-12,Future,2040-11-15,DailySettlement,Final,1,34.75,EUR,MWh,1,5100,88000
            EEX_SYNTH,SYN_DE_BASE,SYN_DE_BASE_204012,2040-12,Future,2040-11-15,DailySettlement,Final,1,78.40,EUR,MWh,1,2400,41000
            """;
        var csvBatch = RegionalMarketIntakeParsers.ParseRetainedSettlementsCsv(
            Guid.NewGuid(), "REGIONAL_CSV", "operator_settlement_upload", "regional-20401115.csv", csv);
        Require(csvBatch.Prices.Length == 5 && csvBatch.Receipt.Documents[0].MediaType == "text/csv", "regional CSV parsed all 5 rows");
        Require(csvBatch.Prices[1].CurrencyCode == "GBP" && csvBatch.Prices[1].QuoteMultiplier == ExactDecimal.Parse("0.01"), "CSV GBp + 0.01 normalized to GBP x 0.01");
        Require(csvBatch.Prices[2].CurrencyCode == "GBP" && csvBatch.Prices[2].QuoteMultiplier == ExactDecimal.Parse("0.01"), "CSV GBP + 0.01 preserved");

        // Refusals: contradictory GBp + 1, bare therm, missing quote_multiplier, unknown header, duplicate header.
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRetainedSettlementsCsv(Guid.NewGuid(), "REGIONAL", "op", "bad-gbp.csv",
            "exchange_code,product_code,contract_code,maturity_period,instrument_kind,business_date,role,publication_state,revision_number,price,currency_code,quote_unit_code,quote_multiplier\n" +
            "ICE_EU,SYN_NBP,SYN_NBP_204012,2040-12,Future,2040-11-15,DailySettlement,Final,1,82.50,GBp,therm_ec,1"), "connector_response");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRetainedSettlementsCsv(Guid.NewGuid(), "REGIONAL", "op", "bad-therm.csv",
            "exchange_code,product_code,contract_code,maturity_period,instrument_kind,business_date,role,publication_state,revision_number,price,currency_code,quote_unit_code,quote_multiplier\n" +
            "ICE_EU,SYN_NBP,SYN_NBP_204012,2040-12,Future,2040-11-15,DailySettlement,Final,1,82.50,GBP,therm,0.01"), "connector_response");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRetainedSettlementsCsv(Guid.NewGuid(), "REGIONAL", "op", "missing-mult.csv",
            "exchange_code,product_code,contract_code,maturity_period,instrument_kind,business_date,role,publication_state,revision_number,price,currency_code,quote_unit_code\n" +
            "NGX,SYN_AECO,SYN_AECO_204012,2040-12,Future,2040-11-15,DailySettlement,Final,1,2.85,CAD,GJ"), "connector_response");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRetainedSettlementsCsv(Guid.NewGuid(), "REGIONAL", "op", "extra-col.csv",
            "exchange_code,unknown_col\nNGX,1"), "connector_response");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRetainedSettlementsCsv(Guid.NewGuid(), "REGIONAL", "op", "dup-col.csv",
            "exchange_code,exchange_code\nNGX,NGX"), "connector_response");

        // JSON refusals: missing quoteMultiplier, GBp + 1, bare therm.
        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "ICE_EU", "op", "no-mult.json",
            "{\"settlements\":[{\"exchangeCode\":\"ICE_EU\",\"productCode\":\"SYN_NBP\",\"contractCode\":\"SYN_NBP_204012\",\"maturityPeriod\":\"2040-12\",\"instrumentKind\":\"Future\",\"businessDate\":\"2040-11-15\",\"role\":\"DailySettlement\",\"publicationState\":\"Final\",\"revisionNumber\":1,\"price\":\"82.50\",\"currencyCode\":\"GBP\",\"quoteUnitCode\":\"therm_ec\"}]}"), "connector_response");
        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "ICE_EU", "op", "bad-gbp.json",
            "{\"settlements\":[{\"exchangeCode\":\"ICE_EU\",\"productCode\":\"SYN_NBP\",\"contractCode\":\"SYN_NBP_204012\",\"maturityPeriod\":\"2040-12\",\"instrumentKind\":\"Future\",\"businessDate\":\"2040-11-15\",\"role\":\"DailySettlement\",\"publicationState\":\"Final\",\"revisionNumber\":1,\"price\":\"82.50\",\"currencyCode\":\"GBp\",\"quoteUnitCode\":\"therm_ec\",\"quoteMultiplier\":\"1\"}]}"), "connector_response");
        RefusedSync(() => ExchangeSettlementFeedClient.ParseRetainedDocument(Guid.NewGuid(), "ICE_EU", "op", "bare-therm.json",
            "{\"settlements\":[{\"exchangeCode\":\"ICE_EU\",\"productCode\":\"SYN_NBP\",\"contractCode\":\"SYN_NBP_204012\",\"maturityPeriod\":\"2040-12\",\"instrumentKind\":\"Future\",\"businessDate\":\"2040-11-15\",\"role\":\"DailySettlement\",\"publicationState\":\"Final\",\"revisionNumber\":1,\"price\":\"82.50\",\"currencyCode\":\"GBP\",\"quoteUnitCode\":\"therm\",\"quoteMultiplier\":\"0.01\"}]}"), "connector_response");

        // 3. EPEX SPOT Europe/Berlin 60m & 15m across 23h spring-forward (2026-03-29 Sun), 24h weekday (2026-03-30 Mon), 25h fall-back (2026-10-25 Sun).
        var berlin = PowerClock.Capture(TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
        static string BuildEpexCsv(PowerClock clock, DateOnly[] days, int minutes, Func<DateTimeOffset, int, string> priceFor)
        {
            var sb = new StringBuilder();
            sb.AppendLine("venue_code,bidding_zone,delivery_date,starts_at_utc,ends_at_utc,price,currency_code,price_unit_code,quote_multiplier");
            var step = TimeSpan.FromMinutes(minutes);
            foreach (var day in days)
            {
                var start = clock.StartOfDay(day).ToUniversalTime();
                var end = clock.StartOfDay(day.AddDays(1)).ToUniversalTime();
                var idx = 0;
                for (var t = start; t < end; t += step, idx++)
                {
                    sb.AppendLine($"EPEX_SYNTH,DE_LU,{day:yyyy-MM-dd},{ConnectorValidation.FormatUtc(t)},{ConnectorValidation.FormatUtc(t + step)},{priceFor(t, idx)},EUR,MWh,1");
                }
            }
            return sb.ToString();
        }

        var springDay = new DateOnly(2026, 3, 29); // Sun: 23h
        var mondayDay = new DateOnly(2026, 3, 30); // Mon: 24h (hours 08..19 = 12 peak hours)
        var fallDay = new DateOnly(2026, 10, 25);  // Sun: 25h

        // Hourly 60m CSV across all 3 days: Monday off-peak=40, peak (08:00..20:00 local)=100 -> Baseload = (12*40+12*100)/24 = 70, Peakload = 100!
        var csv60 = BuildEpexCsv(berlin, [springDay, mondayDay, fallDay], 60, (t, idx) =>
        {
            var local = berlin.LocalAt(t);
            if (DateOnly.FromDateTime(local.Date) == mondayDay)
                return local.Hour is >= 8 and < 20 ? "100" : "40";
            return "50";
        });
        var parsed60 = RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "csv", csv60, berlin, 60, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1"));
        Require(parsed60.Rows.Length == 23 + 24 + 25, $"Expected 72 hourly rows across 23h/24h/25h, got {parsed60.Rows.Length}");
        Require(parsed60.DaySummaries.Length == 3, "3 operating day summaries");
        Require(parsed60.DaySummaries[0].OperatingHours == 23 && parsed60.DaySummaries[0].DayKind == "dst_spring_forward_23h" &&
                parsed60.DaySummaries[0].BaseloadPrice == "50" && parsed60.DaySummaries[0].PeakloadPrice is null && parsed60.DaySummaries[0].PeakloadIntervalCount == 0,
            "23h spring-forward weekend summary exact");
        Require(parsed60.DaySummaries[1].OperatingHours == 24 && parsed60.DaySummaries[1].DayKind == "standard_24h" &&
                parsed60.DaySummaries[1].BaseloadPrice == "70" && parsed60.DaySummaries[1].PeakloadPrice == "100" && parsed60.DaySummaries[1].PeakloadIntervalCount == 12,
            "24h Monday Baseload=70 and Peakload=100 exact");
        Require(parsed60.DaySummaries[2].OperatingHours == 25 && parsed60.DaySummaries[2].DayKind == "dst_fall_back_25h" &&
                parsed60.DaySummaries[2].BaseloadPrice == "50" && parsed60.DaySummaries[2].PeakloadPrice is null,
            "25h fall-back weekend summary exact");
        Require(parsed60.Segments.Length == 2, "spring+monday contiguous (1 segment) + october (1 segment)");

        // 15-minute JSON wrapper across 23h (92), 24h (96), 25h (100) = 288 intervals!
        var jsonRows15 = new List<object>();
        foreach (var day in new[] { springDay, mondayDay, fallDay })
        {
            var start = berlin.StartOfDay(day).ToUniversalTime();
            var end = berlin.StartOfDay(day.AddDays(1)).ToUniversalTime();
            for (var t = start; t < end; t += TimeSpan.FromMinutes(15))
            {
                var local = berlin.LocalAt(t);
                var px = DateOnly.FromDateTime(local.Date) == mondayDay && local.Hour is >= 8 and < 20 ? "80" : "60";
                jsonRows15.Add(new
                {
                    venue_code = "EPEX_SYNTH", bidding_zone = "DE_LU", delivery_date = day.ToString("yyyy-MM-dd"),
                    starts_at_utc = ConnectorValidation.FormatUtc(t), ends_at_utc = ConnectorValidation.FormatUtc(t.AddMinutes(15)),
                    price = px, currency_code = "EUR", price_unit_code = "MWh", quote_multiplier = "1"
                });
            }
        }
        var parsed15 = RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "json", JsonSerializer.Serialize(new { intervals = jsonRows15 }), berlin, 15, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1"));
        Require(parsed15.Rows.Length == 92 + 96 + 100, "15-minute 23h/24h/25h counts exact (92+96+100=288)");
        Require(parsed15.DaySummaries[1].IntervalCount == 96 && parsed15.DaySummaries[1].PeakloadIntervalCount == 48 &&
                parsed15.DaySummaries[1].BaseloadPrice == "70" && parsed15.DaySummaries[1].PeakloadPrice == "80",
            "15-minute Monday Baseload=70 and Peakload=80 exact");

        // Refusals: missing 1 hour on 25h fall-back day (24 rows instead of 25), wrong currency, wrong multiplier, mixed zones, extra JSON wrapper key.
        var fallLines = BuildEpexCsv(berlin, [fallDay], 60, (_, _) => "50").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var incompleteFall = string.Join('\n', fallLines.Take(fallLines.Length - 1));
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "csv", incompleteFall, berlin, 60, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1")), "regional_power_dst_incomplete");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "csv", BuildEpexCsv(berlin, [mondayDay], 60, (_, _) => "50").Replace(",EUR,", ",USD,"),
            berlin, 60, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1")), "regional_power_currency");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "csv", BuildEpexCsv(berlin, [mondayDay], 60, (_, _) => "50").Replace(",MWh,1", ",MWh,0.01"),
            berlin, 60, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1")), "regional_power_unit");
        var mixedZoneLines = BuildEpexCsv(berlin, [mondayDay], 60, (_, _) => "50").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToArray();
        mixedZoneLines[2] = mixedZoneLines[2].Replace(",DE_LU,", ",FR,");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "csv", string.Join('\n', mixedZoneLines), berlin, 60, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1")), "regional_power_scope");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "json", "{\"intervals\":[],\"extra\":1}", berlin, 60, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1")), "regional_power_file");
        var trailingQuoteCsv = BuildEpexCsv(berlin, [mondayDay], 60, (_, _) => "50").Replace(",50,", ",\"50\"99,");
        RefusedSync(() => RegionalMarketIntakeParsers.ParseRegionalPowerIntervalFile(
            "csv", trailingQuoteCsv, berlin, 60, "eur", "EUR", "megawatt_hour", "MWh", ExactDecimal.Parse("1")), "regional_power_file");
    }

    sealed class StaticHandler(HttpStatusCode status, string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
    }

    sealed class RedirectUriHandler(Uri redirectedUri, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(request.Method, redirectedUri),
                Content = new StringContent(body, Encoding.UTF8, "application/xml")
            });
    }

    sealed class CaptureUriHandler(Action<Uri> onUri, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            onUri(request.RequestUri!);
            return base.SendAsync(request, ct);
        }
    }

    sealed class CmeAuthAndPayloadHandler(string payload, bool addSyntheticHeader = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "auth.cmegroup.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"synthetic-token\",\"expires_in\":3600,\"token_type\":\"Bearer\"}", Encoding.UTF8, "application/json")
                });
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            if (addSyntheticHeader) resp.Headers.Add(ConnectorHttpGuard.SyntheticProxyHeader, "true");
            return Task.FromResult(resp);
        }
    }

    static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    static void RefusedSync(Action action, string expectedCode)
    {
        try { action(); }
        catch (MarketDataException e) when (e.Code == expectedCode) { return; }
        throw new Exception($"Expected MarketDataException({expectedCode})");
    }

    static async Task RefusedAsync(Func<Task> action, string expectedCode)
    {
        try { await action(); }
        catch (MarketDataException e) when (e.Code == expectedCode) { return; }
        throw new Exception($"Expected MarketDataException({expectedCode})");
    }
}
