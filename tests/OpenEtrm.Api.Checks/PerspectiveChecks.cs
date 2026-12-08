using System.Text.Json;
using System.Text.Json.Nodes;
using OpenEtrm.Api;
using OpenEtrm.MarketData;

static class PerspectiveChecks
{
    static readonly string[] FullTraderPermissions =
    [
        "ReadMarketData", "ReadTrades", "ReadPhysical", "ReadGasOperations",
        "ReadFacilityQuantities", "RunScenario", "ReadTradeParties", "ReadSettlementStatements",
        "ReadJobs", "UseAssistantWorkspace"
    ];

    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    static JsonElement ValidDefinition(string name = "Power & Risk Desk", string? basePreset = "power", string? schedulingDesk = "power") =>
        Json(new
        {
            version = 1,
            name,
            basePreset,
            schedulingDesk,
            landing = new { kind = "page", target = "physical-power" },
            sidebar = new
            {
                groups = new object[]
                {
                    new
                    {
                        label = "Trading",
                        entries = new object[]
                        {
                            new { kind = "page", id = "physical-power" },
                            new { kind = "page", id = "futures" },
                            new { kind = "blotter_view", name = "Power Positions" }
                        }
                    },
                    new
                    {
                        label = "Markets & Risk",
                        entries = new object[]
                        {
                            new { kind = "page", id = "delivery" },
                            new { kind = "page", id = "risk-scenarios" }
                        }
                    }
                }
            }
        });

    static void ExpectInvalid(JsonElement definition, string[] permissions, string[] blotterViews, string reason)
    {
        try
        {
            Perspectives.ValidateDefinition(definition, permissions, blotterViews);
            throw new Exception($"Expected perspective_invalid: {reason}");
        }
        catch (MarketDataException e) when (e.Code == "perspective_invalid") { }
    }

    public static void Run()
    {
        // 1. Valid definitions pass (page landing and blotter_view landing).
        var valid = ValidDefinition();
        var parsed = Perspectives.ValidateDefinition(valid, FullTraderPermissions, ["Power Positions"]);
        if (parsed.Name != "Power & Risk Desk" || parsed.BasePreset != "power" || parsed.SchedulingDesk != "power")
            throw new Exception("Valid perspective parsed unexpectedly.");

        var blotterLanding = Json(new
        {
            version = 1,
            name = "Blotter Focus",
            basePreset = (string?)null,
            schedulingDesk = (string?)null,
            landing = new { kind = "blotter_view", name = "Power Positions" },
            sidebar = new
            {
                groups = new object[]
                {
                    new
                    {
                        label = "Desk",
                        entries = new object[]
                        {
                            new { kind = "blotter_view", name = "Power Positions" },
                            new { kind = "page", id = "market" }
                        }
                    }
                }
            }
        });
        Perspectives.ValidateDefinition(blotterLanding, ["ReadMarketData", "ReadTrades"], ["Power Positions"]);

        // 2. Reject invalid versions, extra/financial fields, reserved names, bad lengths, duplicates, and unpermitted entries.
        foreach (var (payload, reason) in new (string, string)[]
        {
            ("""{"version":2,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "version 2"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"asOf":"2026-10-30","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "asOf financial field"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"snapshotId":"00000000-0000-0000-0000-000000000001","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "snapshotId financial field"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"knownAt":"2026-10-30T00:00:00Z","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "knownAt financial field"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"docks":[],"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "Phase 2 docks field rejected in Phase 1"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"defaultFilters":{},"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "Phase 2 defaultFilters rejected in Phase 1"),
            ("""{"version":1,"name":"All","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "reserved name All"),
            ("""{"version":1,"name":"power & iso","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "reserved name Power & ISO"),
            ("""{"version":1,"name":"risk_settlements","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "reserved preset code"),
            ("""{"version":1,"name":"  Padded ","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "untrimmed name"),
            ("""{"version":1,"name":"Bad\nName","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "control char in name"),
            ("""{"version":1,"name":"Desk","basePreset":"unknown","schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "unknown basePreset"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":"coal","landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "unknown schedulingDesk"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"futures"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "landing not in sidebar"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"dock","dockId":"d1"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]}]}}""", "unknown landing kind"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[]}}""", "empty groups"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"Markets","entries":[{"kind":"page","id":"market"}]},{"label":"markets","entries":[{"kind":"page","id":"delivery"}]}]}}""", "duplicate group label"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"market"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"market"}]},{"label":"B","entries":[{"kind":"page","id":"market"}]}]}}""", "duplicate page id"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"ppa"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"ppa"}]}]}}""", "non-sidebar page ppa"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"interval-curves"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"interval-curves"}]}]}}""", "switched page interval-curves"),
            ("""{"version":1,"name":"Desk","basePreset":null,"schedulingDesk":null,"landing":{"kind":"page","target":"iso-ftr-auctions"},"sidebar":{"groups":[{"label":"A","entries":[{"kind":"page","id":"iso-ftr-auctions"}]}]}}""", "unimplemented page id"),
        })
        {
            ExpectInvalid(JsonDocument.Parse(payload).RootElement, FullTraderPermissions, ["Power Positions"], reason);
        }

        // Permission enforcement on save.
        ExpectInvalid(valid, ["ReadMarketData", "ReadTrades"], ["Power Positions"], "missing ReadPhysical and RunScenario");
        ExpectInvalid(blotterLanding, ["ReadMarketData"], ["Power Positions"], "blotter_view without ReadTrades");
        ExpectInvalid(blotterLanding, ["ReadMarketData", "ReadTrades"], [], "blotter_view not in saved blotter views");

        // Group count and entry count bounds.
        var nineGroups = Json(new
        {
            version = 1,
            name = "Too Many Groups",
            basePreset = (string?)null,
            schedulingDesk = (string?)null,
            landing = new { kind = "page", target = "dashboard" },
            sidebar = new
            {
                groups = new[] { "dashboard", "new-trade", "futures", "options", "lifecycle", "market", "delivery", "interval-series", "exchange-intake" }
                    .Select((p, i) => new { label = $"Group {i + 1}", entries = new[] { new { kind = "page", id = p } } }).ToArray()
            }
        });
        ExpectInvalid(nineGroups, FullTraderPermissions, [], "more than 8 groups");

        var seventeenEntries = Json(new
        {
            version = 1,
            name = "Too Many Entries",
            basePreset = (string?)null,
            schedulingDesk = (string?)null,
            landing = new { kind = "page", target = "dashboard" },
            sidebar = new
            {
                groups = new[]
                {
                    new
                    {
                        label = "Crowded",
                        entries = new[]
                        {
                            "dashboard", "new-trade", "futures", "options", "lifecycle", "physical-power",
                            "market", "delivery", "interval-series", "exchange-intake", "curve-marks",
                            "vol-surfaces", "risk", "risk-pnl", "risk-scenarios", "risk-var", "margin"
                        }.Select(p => new { kind = "page", id = p }).ToArray()
                    }
                }
            }
        });
        ExpectInvalid(seventeenEntries, FullTraderPermissions, [], "more than 16 entries in a group");

        // Newly integrated market pages remain available to personal perspectives.
        foreach (var page in new[] { "fx-markets", "iso-auctions" })
        {
            var definition = Json(new
            {
                version = 1, name = "Market Desk", basePreset = (string?)null,
                schedulingDesk = (string?)null,
                landing = new { kind = "page", target = page },
                sidebar = new { groups = new[] { new { label = "Markets", entries = new[] { new { kind = "page", id = page } } } } }
            });
            Perspectives.ValidateDefinition(definition, ["ReadMarketData"], []);
            ExpectInvalid(definition, ["ReadTrades"], [], "market page without ReadMarketData");
        }

        // 3. Permission parity & built-in presets filtering.
        var viewerPages = Perspectives.AvailablePages(["ReadMarketData"]).Select(p => p.Id).Order().ToArray();
        var expectedViewer = new[] { "curve-marks", "dashboard", "delivery", "exchange-intake", "fx-markets", "interval-series", "iso-auctions", "jobs", "market", "reference" };
        if (!viewerPages.SequenceEqual(expectedViewer))
            throw new Exception($"Viewer available pages mismatch: {string.Join(", ", viewerPages)}");

        var adminPages = Perspectives.AvailablePages(["ManageAccess", "ManageIdentities"]).Select(p => p.Id).Order().ToArray();
        if (!adminPages.SequenceEqual(["admin", "jobs"]))
            throw new Exception($"Admin available pages mismatch: {string.Join(", ", adminPages)}");

        var aiPages = Perspectives.AvailablePages(["ManageAgents"]).Select(p => p.Id).Order().ToArray();
        if (!aiPages.SequenceEqual(["ai", "jobs"]))
            throw new Exception($"AI admin available pages mismatch: {string.Join(", ", aiPages)}");

        var adminPresets = Perspectives.BuiltInPresets(["ManageAccess", "ManageIdentities"]).Select(p => p.Code).ToArray();
        if (!adminPresets.SequenceEqual(["all"]))
            throw new Exception($"Admin should only see All preset, saw: {string.Join(", ", adminPresets)}");

        var traderBuiltIns = Perspectives.BuiltInPresets(FullTraderPermissions);
        var traderPresets = traderBuiltIns.Select(p => p.Code).ToArray();
        if (!traderPresets.SequenceEqual(["all", "power", "gas", "crude", "lng", "risk_settlements"]))
            throw new Exception($"Full trader presets mismatch: {string.Join(", ", traderPresets)}");
        var powerPresetPages = traderBuiltIns.Single(p => p.Code == "power").Groups.SelectMany(g => g.Entries).Select(e => e.Id).ToArray();
        if (!powerPresetPages.Contains("iso-auctions"))
            throw new Exception("Power & ISO preset must include ISO LMPs & auctions (iso-auctions).");
        var riskPresetPages = traderBuiltIns.Single(p => p.Code == "risk_settlements").Groups.SelectMany(g => g.Entries).Select(e => e.Id).ToArray();
        if (!riskPresetPages.Contains("fx-markets"))
            throw new Exception("Risk & Settlements preset must include FX markets (fx-markets).");

        var tradeOnlyPresets = Perspectives.BuiltInPresets(["ReadMarketData", "ReadTrades"]).Select(p => p.Code).ToArray();
        if (tradeOnlyPresets.Contains("risk_settlements"))
            throw new Exception("Risk & Settlements preset must not appear without RunScenario or ReadSettlementStatements.");

        // 4. Unavailable entry detection when permissions or Blotter views change after save.
        var unavailable = Perspectives.FindUnavailableEntries(valid, ["ReadMarketData", "ReadTrades"], []);
        var reasons = unavailable.Select(u => (u.Kind, u.Id ?? u.Name, u.Reason)).OrderBy(x => x.Item2).ToArray();
        if (reasons.Length != 3
            || !reasons.Contains(("blotter_view", "Power Positions", "blotter_view_missing"))
            || !reasons.Contains(("page", "physical-power", "permission_unavailable"))
            || !reasons.Contains(("page", "risk-scenarios", "permission_unavailable")))
            throw new Exception($"Unavailable entry detection mismatch: {JsonSerializer.Serialize(unavailable)}");

        // Lone UTF-16 surrogate and duplicate JSON property keys must be refused cleanly.
        var surrogateJson = "{\"version\":1,\"name\":\"Bad\\uD800Name\",\"basePreset\":null,\"schedulingDesk\":null,\"landing\":{\"kind\":\"page\",\"target\":\"market\"},\"sidebar\":{\"groups\":[{\"label\":\"Markets\",\"entries\":[{\"kind\":\"page\",\"id\":\"market\"}]}]}}";
        ExpectInvalid(JsonDocument.Parse(surrogateJson).RootElement, FullTraderPermissions, [], "lone UTF-16 surrogate in name");
        var duplicateKeyJson = "{\"version\":1,\"name\":\"A\",\"name\":\"B\",\"basePreset\":null,\"schedulingDesk\":null,\"landing\":{\"kind\":\"page\",\"target\":\"market\"},\"sidebar\":{\"groups\":[{\"label\":\"Markets\",\"entries\":[{\"kind\":\"page\",\"id\":\"market\"}]}]}}";
        ExpectInvalid(JsonDocument.Parse(duplicateKeyJson).RootElement, FullTraderPermissions, [], "duplicate JSON property keys");

        // 5. Plain-language assistant proposal preview (create and update/rename target metadata).
        var saveBody = JsonNode.Parse(JsonSerializer.Serialize(new
        {
            requestId = Guid.NewGuid(),
            id = (Guid?)null,
            expectedVersion = (Guid?)null,
            activate = true,
            definition = valid
        }, JsonSerializerOptions.Web))!;
        var preview = Perspectives.BuildSavePreview(saveBody, FullTraderPermissions, ["Power Positions"]);
        if (preview["action"]?.GetValue<string>() != "create"
            || preview["name"]?.GetValue<string>() != "Power & Risk Desk"
            || preview["activate"]?.GetValue<bool>() != true
            || preview["landing"]?.GetValue<string>() != "Operating facilities"
            || preview["schedulingDesk"]?.GetValue<string>() != "Power"
            || preview["hiddenPages"]?.AsArray().Count == 0
            || preview["missingBlotterViews"]?.AsArray().Count != 0
            || preview["unauthorizedPages"]?.AsArray().Count != 0)
            throw new Exception($"Unexpected save preview: {preview.ToJsonString()}");

        var updateBody = JsonNode.Parse(JsonSerializer.Serialize(new
        {
            requestId = Guid.NewGuid(),
            id = Guid.NewGuid(),
            expectedVersion = Guid.NewGuid(),
            activate = false,
            definition = valid
        }, JsonSerializerOptions.Web))!;
        var updatePreview = Perspectives.BuildSavePreview(updateBody, FullTraderPermissions, ["Power Positions"], existingName: "Daily Gas Desk", targetFound: true, versionMatches: false);
        if (updatePreview["action"]?.GetValue<string>() != "update"
            || updatePreview["existingName"]?.GetValue<string>() != "Daily Gas Desk"
            || updatePreview["targetFound"]?.GetValue<bool>() != true
            || updatePreview["versionMatches"]?.GetValue<bool>() != false)
            throw new Exception($"Unexpected update preview: {updatePreview.ToJsonString()}");

        // 6. Assistant operation catalog & discovery contract.
        var catalogOp = AssistantOperations.RequireRead("perspectives.catalog_v1");
        if (catalogOp.Page != Perspectives.Page || catalogOp.Method != "GET" || catalogOp.RequiresApproval || !catalogOp.CurrentOnly || catalogOp.NeedsFinancialContext)
            throw new Exception("perspectives.catalog_v1 classification mismatch.");

        foreach (var writeId in new[] { "perspectives.save_v1", "perspectives.select_v1" })
        {
            var writeOp = AssistantOperations.Find(writeId);
            if (writeOp is not { Page: Perspectives.Page, Method: "POST", RequiresApproval: true, CurrentOnly: true, NeedsFinancialContext: false })
                throw new Exception($"{writeId} must require approval in current working context without financial context.");
            try
            {
                AssistantOperations.RequireRead(writeId);
                throw new Exception($"{writeId} must not be callable as a read.");
            }
            catch (ToolRefusal e) when (e.Code == "approval_required") { }
        }

        if (AssistantOperations.Find("perspectives.delete_v1") is not null)
            throw new Exception("Perspective deletion must stay outside the assistant operation catalog.");

        var discover = AgentTools.Parse("discover_page_operations", Json(new { page = Perspectives.Page, panelId = (string?)null, operation = (string?)null }));
        if (discover.Operation.Id != "workspace.discover_v1")
            throw new Exception("discover_page_operations must accept the perspectives page.");

        Console.WriteLine("PASS perspectives: schema validation, permission parity, presets, unavailable detection, review preview, and assistant operations");
    }
}
