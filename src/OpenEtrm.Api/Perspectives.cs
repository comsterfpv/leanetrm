using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SavePerspectiveRequest(
    [property: JsonRequired] Guid RequestId,
    Guid? Id,
    Guid? ExpectedVersion,
    [property: JsonRequired] JsonElement Definition,
    bool? Activate = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeletePerspectiveRequest(
    [property: JsonRequired] Guid RequestId,
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] Guid ExpectedVersion);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectPerspectiveRequest(
    [property: JsonRequired] Guid RequestId,
    [property: JsonRequired] string SelectedKind,
    string? PresetCode,
    Guid? PerspectiveId);

public sealed record PerspectivePageSpec(string Id, string Label, string Group);
public sealed record PerspectiveEntry(string Kind, string? Id, string? Name);
public sealed record PerspectiveGroup(string Label, PerspectiveEntry[] Entries);
public sealed record PerspectiveLanding(string Kind, string? Target, string? Name);
public sealed record ParsedPerspectiveDefinition(
    string Name,
    string? BasePreset,
    string? SchedulingDesk,
    PerspectiveLanding Landing,
    PerspectiveGroup[] Groups);
public sealed record PerspectivePreset(
    string Code,
    string Name,
    string? SchedulingDesk,
    PerspectiveLanding? Landing,
    PerspectiveGroup[] Groups);
public sealed record UnavailablePerspectiveEntry(
    string Kind,
    string? Id,
    string? Name,
    string Label,
    string Reason);

// Account-owned sidebar perspectives inside a single security.workspace (D79, D238).
// Structural navigation curation only: never stores dates, closes, cutoffs, figures, or authority.
public static class Perspectives
{
    public const string Page = "perspectives";
    public const int Version = 1;
    public const int MaxPerspectives = 20;
    public const int MaxGroups = 8;
    public const int MaxEntriesPerGroup = 16;
    public const int MaxNameLength = 60;
    public const int MaxGroupLabelLength = 40;
    public const int MaxBytes = 24000;

    private const string ReviewNote =
        "Perspectives only organize sidebar navigation and landing views. Permissions, market close, knowledge cutoff, and pricing policies are not changed.";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
    };

    private sealed record PageRegistration(string Id, string Label, string Group, Func<HashSet<string>, bool> Allowed);
    private sealed record PresetSpec(
        string Code,
        string Name,
        string? SchedulingDesk,
        Func<HashSet<string>, bool> Offered,
        string[] LandingPriority,
        (string Label, string[] Pages)[] Groups);

    private static readonly string[] AiPermissions =
        ["ReadModelUsage", "ManageModelProviders", "ManageAgents", "ManageAssistantPrompts"];

    private static readonly Dictionary<string, string> DeskLabels = new(StringComparer.Ordinal)
    {
        ["gas"] = "Gas",
        ["power"] = "Power",
        ["crude"] = "Crude",
        ["lng"] = "LNG",
    };

    private static bool All(HashSet<string> held, params string[] needed) => needed.All(held.Contains);

    // Matches web/src/navigation-groups.ts, web/src/facilities-views.ts, and web/src/agent-settings.ts exactly.
    private static readonly PageRegistration[] RegisteredPages =
    [
        new("dashboard", "Dashboard", "Overview", h => All(h, "ReadMarketData")),
        new("new-trade", "New trade", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("futures", "Blotter", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("options", "Options", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("lifecycle", "Lifecycle", "Trading", h => All(h, "ReadMarketData", "ReadTrades")),
        new("physical-power", "Operating facilities", "Trading", h => All(h, "ReadMarketData", "ReadPhysical")),
        new("market", "Curves & prices", "Markets", h => All(h, "ReadMarketData")),
        new("fx-markets", "FX markets", "Markets", h => All(h, "ReadMarketData")),
        new("iso-auctions", "ISO LMPs & auctions", "Markets", h => All(h, "ReadMarketData")),
        new("delivery", "Delivery prices", "Markets", h => All(h, "ReadMarketData")),
        new("interval-series", "Interval data", "Markets", h => All(h, "ReadMarketData")),
        new("exchange-intake", "Exchange intake", "Markets", h => All(h, "ReadMarketData")),
        new("curve-marks", "Volatility & correlation", "Markets", h => All(h, "ReadMarketData")),
        new("vol-surfaces", "Vol surfaces", "Markets", h => All(h, "ReadMarketData", "ReadTrades")),
        new("risk", "Reports", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-pnl", "P&L explain", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-scenarios", "Scenarios & Greeks", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-var", "VaR / ES", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("margin", "Margin", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("risk-runs", "Run history", "Risk", h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")),
        new("facilities-position", "Gas day position", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades", "ReadGasOperations")),
        new("physical-operations", "Trade deliveries", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("facilities-transport", "Nominations & transport", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades", "ReadGasOperations")),
        new("facilities", "Storage & allocations", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("facilities-crude", "Receipts & dispatches", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("rec-inventory", "REC inventory", "Scheduling", h => All(h, "ReadMarketData", "ReadTrades")),
        new("settlement-statements", "Statements", "Settlements", h => All(h, "ReadMarketData", "ReadTrades", "ReadTradeParties", "ReadSettlementStatements")),
        new("settlement-documents", "Documents", "Settlements", h => All(h, "ReadMarketData", "ReadTrades", "ReadTradeParties", "ReadSettlementStatements")),
        new("reference", "Reference Data", "Reference Data", h => All(h, "ReadMarketData")),
        new("end-of-day", "End of day", "Administration", h => All(h, "ReadJobs", "ReadMarketData")),
        new("jobs", "Jobs", "Administration", h => h.Count > 0),
        new("admin", "Users & access", "Administration", h => All(h, "ManageAccess")),
        new("ai", "AI", "Administration", h => AiPermissions.Any(h.Contains)),
    ];

    private static readonly Dictionary<string, PageRegistration> PagesById =
        RegisteredPages.ToDictionary(p => p.Id, StringComparer.Ordinal);

    private static readonly PresetSpec[] CuratedPresets =
    [
        new(
            "power",
            "Power & ISO",
            "power",
            h => All(h, "ReadMarketData"),
            ["physical-power", "futures", "iso-auctions", "delivery", "market"],
            [
                ("Trading", ["physical-power", "new-trade", "futures", "options", "lifecycle"]),
                ("Markets", ["iso-auctions", "delivery", "interval-series", "market", "vol-surfaces"]),
                ("Scheduling", ["rec-inventory"]),
                ("Risk", ["risk", "risk-scenarios", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ]),
        new(
            "gas",
            "Gas",
            "gas",
            h => All(h, "ReadMarketData", "ReadTrades"),
            ["facilities-position", "physical-operations", "futures", "market"],
            [
                ("Scheduling", ["facilities-position", "physical-operations", "facilities-transport", "facilities"]),
                ("Trading", ["new-trade", "futures", "options", "lifecycle"]),
                ("Markets", ["market", "curve-marks", "vol-surfaces"]),
                ("Risk", ["risk", "risk-pnl", "risk-scenarios", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ]),
        new(
            "crude",
            "Crude",
            "crude",
            h => All(h, "ReadMarketData", "ReadTrades"),
            ["physical-operations", "facilities-crude", "futures", "market"],
            [
                ("Scheduling", ["physical-operations", "facilities-crude"]),
                ("Trading", ["new-trade", "futures", "options", "lifecycle"]),
                ("Markets", ["market", "exchange-intake", "vol-surfaces"]),
                ("Risk", ["risk", "risk-pnl", "risk-scenarios", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ]),
        new(
            "lng",
            "LNG",
            "lng",
            h => All(h, "ReadMarketData", "ReadTrades"),
            ["physical-operations", "futures", "market"],
            [
                ("Scheduling", ["physical-operations"]),
                ("Trading", ["new-trade", "futures", "lifecycle"]),
                ("Markets", ["market"]),
                ("Risk", ["risk", "risk-pnl", "margin"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Reference", ["reference"]),
            ]),
        new(
            "risk_settlements",
            "Risk & Settlements",
            null,
            h => All(h, "ReadMarketData", "ReadTrades", "RunScenario")
                || All(h, "ReadMarketData", "ReadTrades", "ReadTradeParties", "ReadSettlementStatements"),
            ["risk", "settlement-statements", "dashboard", "futures"],
            [
                ("Overview", ["dashboard", "futures"]),
                ("Markets", ["fx-markets"]),
                ("Risk", ["risk", "risk-pnl", "risk-scenarios", "risk-var", "margin", "risk-runs"]),
                ("Settlements", ["settlement-statements", "settlement-documents"]),
                ("Operations", ["end-of-day", "jobs"]),
            ]),
    ];

    private static readonly Dictionary<string, string> PresetNames = new(StringComparer.Ordinal)
    {
        ["all"] = "All",
        ["power"] = "Power & ISO",
        ["gas"] = "Gas",
        ["crude"] = "Crude",
        ["lng"] = "LNG",
        ["risk_settlements"] = "Risk & Settlements",
    };

    private static readonly HashSet<string> ValidPresetCodes = new(PresetNames.Keys, StringComparer.Ordinal);

    private static readonly HashSet<string> ReservedNames = new(
        PresetNames.Keys.Concat(PresetNames.Values),
        StringComparer.OrdinalIgnoreCase);

    private static MarketDataException Invalid(string? detail = null) =>
        new("perspective_invalid", detail ?? "Supply a valid perspective definition. Dates, market closes, authority, and figures cannot be saved in a perspective.");

    private static MarketDataException Conflict() =>
        new("perspective_conflict", "This perspective changed. Reload perspectives before saving or deleting it.");

    private static MarketDataException NameConflict() =>
        new("perspective_name_conflict", "Another personal perspective already uses this name. Choose a distinct name.");

    private static MarketDataException RequestConflict() =>
        new("perspective_request_conflict", "This request id already carried a different perspective change. Reload before trying again.");

    private static MarketDataException Limit() =>
        new("perspective_limit", $"Keep at most {MaxPerspectives} personal perspectives per account.");

    private static int SafeUtf8ByteCount(string text)
    {
        try
        {
            return StrictUtf8.GetByteCount(text);
        }
        catch (EncoderFallbackException)
        {
            throw Invalid();
        }
    }

    private static void EnsureValidText(string? text)
    {
        if (text is null) return;
        _ = SafeUtf8ByteCount(text);
    }

    private static void Exactly(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw Invalid();
        }
        if (seen.Count != names.Length) throw Invalid();
    }

    private static string RequiredText(JsonElement value, int maxLength, string field)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim() || text.Length > maxLength || text.Any(char.IsControl))
            throw Invalid($"Supply a trimmed {field} of 1 to {maxLength} printable characters.");
        EnsureValidText(text);
        return text;
    }

    public static PerspectivePageSpec[] AvailablePages(IEnumerable<string> permissions)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        return RegisteredPages
            .Where(p => p.Allowed(held))
            .Select(p => new PerspectivePageSpec(p.Id, p.Label, p.Group))
            .ToArray();
    }

    public static PerspectivePreset[] BuiltInPresets(IEnumerable<string> permissions)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var available = RegisteredPages.Where(p => p.Allowed(held)).ToArray();
        if (available.Length == 0) return [];

        var allGroups = available
            .GroupBy(p => p.Group, StringComparer.Ordinal)
            .Select(g => new PerspectiveGroup(g.Key, g.Select(p => new PerspectiveEntry("page", p.Id, null)).ToArray()))
            .ToArray();
        var presets = new List<PerspectivePreset>
        {
            new("all", "All", null, null, allGroups)
        };

        var availableIds = available.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var spec in CuratedPresets)
        {
            if (!spec.Offered(held)) continue;
            var groups = spec.Groups
                .Select(g => new PerspectiveGroup(
                    g.Label,
                    g.Pages.Where(availableIds.Contains).Select(id => new PerspectiveEntry("page", id, null)).ToArray()))
                .Where(g => g.Entries.Length > 0)
                .ToArray();
            if (groups.Length == 0) continue;
            var listed = groups.SelectMany(g => g.Entries).Select(e => e.Id!).ToHashSet(StringComparer.Ordinal);
            var landingTarget = spec.LandingPriority.FirstOrDefault(listed.Contains) ?? groups[0].Entries[0].Id!;
            presets.Add(new(spec.Code, spec.Name, spec.SchedulingDesk, new("page", landingTarget, null), groups));
        }
        return presets.ToArray();
    }

    public static ParsedPerspectiveDefinition ValidateDefinition(
        JsonElement definition,
        IEnumerable<string> permissions,
        IEnumerable<string> blotterViews)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var views = blotterViews.ToHashSet(StringComparer.Ordinal);
        var canReadBlotter = All(held, "ReadMarketData", "ReadTrades");

        try
        {
            if (SafeUtf8ByteCount(definition.GetRawText()) > MaxBytes)
                throw Invalid($"A perspective definition may be at most {MaxBytes} bytes.");
            Exactly(definition, "version", "name", "basePreset", "schedulingDesk", "landing", "sidebar");

            var versionProp = definition.GetProperty("version");
            if (versionProp.ValueKind != JsonValueKind.Number || !versionProp.TryGetInt32(out var version) || version != Version)
                throw Invalid();

            var name = RequiredText(definition.GetProperty("name"), MaxNameLength, "perspective name");
            if (ReservedNames.Contains(name))
                throw Invalid("Choose a personal name distinct from the built-in presets.");

            string? basePreset = null;
            var basePresetProp = definition.GetProperty("basePreset");
            if (basePresetProp.ValueKind != JsonValueKind.Null)
            {
                if (basePresetProp.ValueKind != JsonValueKind.String || basePresetProp.GetString() is not string bp || !ValidPresetCodes.Contains(bp))
                    throw Invalid();
                basePreset = bp;
            }

            string? schedulingDesk = null;
            var deskProp = definition.GetProperty("schedulingDesk");
            if (deskProp.ValueKind != JsonValueKind.Null)
            {
                if (deskProp.ValueKind != JsonValueKind.String || deskProp.GetString() is not string dk || !DeskLabels.ContainsKey(dk))
                    throw Invalid();
                schedulingDesk = dk;
            }

            var sidebar = definition.GetProperty("sidebar");
            Exactly(sidebar, "groups");
            var groupsElement = sidebar.GetProperty("groups");
            if (groupsElement.ValueKind != JsonValueKind.Array) throw Invalid();
            var groupCount = groupsElement.GetArrayLength();
            if (groupCount is < 1 or > MaxGroups) throw Invalid($"Include between 1 and {MaxGroups} sidebar groups.");

            var seenGroupLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenPages = new HashSet<string>(StringComparer.Ordinal);
            var seenBlotterViews = new HashSet<string>(StringComparer.Ordinal);
            var parsedGroups = new List<PerspectiveGroup>(groupCount);

            foreach (var groupElement in groupsElement.EnumerateArray())
            {
                Exactly(groupElement, "label", "entries");
                var groupLabel = RequiredText(groupElement.GetProperty("label"), MaxGroupLabelLength, "group label");
                if (!seenGroupLabels.Add(groupLabel))
                    throw Invalid("Sidebar group labels must be distinct.");

                var entriesElement = groupElement.GetProperty("entries");
                if (entriesElement.ValueKind != JsonValueKind.Array) throw Invalid();
                var entryCount = entriesElement.GetArrayLength();
                if (entryCount is < 1 or > MaxEntriesPerGroup)
                    throw Invalid($"Each group must list between 1 and {MaxEntriesPerGroup} entries.");

                var parsedEntries = new List<PerspectiveEntry>(entryCount);
                foreach (var entryElement in entriesElement.EnumerateArray())
                {
                    if (entryElement.ValueKind != JsonValueKind.Object || !entryElement.TryGetProperty("kind", out var kindProp) || kindProp.ValueKind != JsonValueKind.String)
                        throw Invalid();
                    switch (kindProp.GetString())
                    {
                        case "page":
                            Exactly(entryElement, "kind", "id");
                            if (entryElement.GetProperty("id").ValueKind != JsonValueKind.String) throw Invalid();
                            var pageId = entryElement.GetProperty("id").GetString()!;
                            if (!PagesById.TryGetValue(pageId, out var registration))
                                throw Invalid("Every sidebar page must be a registered application page.");
                            if (!registration.Allowed(held))
                                throw Invalid($"Your current permissions do not allow adding {registration.Label}.");
                            if (!seenPages.Add(pageId))
                                throw Invalid("List each page at most once in a perspective.");
                            parsedEntries.Add(new("page", pageId, null));
                            break;

                        case "blotter_view":
                            Exactly(entryElement, "kind", "name");
                            var viewName = RequiredText(entryElement.GetProperty("name"), MaxNameLength, "Blotter view name");
                            if (!canReadBlotter)
                                throw Invalid("Blotter permissions are required to pin a saved Blotter view.");
                            if (!views.Contains(viewName))
                                throw Invalid($"Saved Blotter view \"{viewName}\" was not found.");
                            if (!seenBlotterViews.Add(viewName))
                                throw Invalid("Pin each saved Blotter view at most once in a perspective.");
                            parsedEntries.Add(new("blotter_view", null, viewName));
                            break;

                        default:
                            throw Invalid();
                    }
                }
                parsedGroups.Add(new(groupLabel, parsedEntries.ToArray()));
            }

            var landingElement = definition.GetProperty("landing");
            if (landingElement.ValueKind != JsonValueKind.Object || !landingElement.TryGetProperty("kind", out var landingKindProp) || landingKindProp.ValueKind != JsonValueKind.String)
                throw Invalid();

            PerspectiveLanding landing;
            switch (landingKindProp.GetString())
            {
                case "page":
                    Exactly(landingElement, "kind", "target");
                    if (landingElement.GetProperty("target").ValueKind != JsonValueKind.String) throw Invalid();
                    var target = landingElement.GetProperty("target").GetString()!;
                    if (!seenPages.Contains(target))
                        throw Invalid("The landing page must appear in the perspective sidebar.");
                    landing = new("page", target, null);
                    break;

                case "blotter_view":
                    Exactly(landingElement, "kind", "name");
                    var landingView = RequiredText(landingElement.GetProperty("name"), MaxNameLength, "landing Blotter view");
                    if (!seenBlotterViews.Contains(landingView))
                        throw Invalid("The landing Blotter view must appear in the perspective sidebar.");
                    landing = new("blotter_view", null, landingView);
                    break;

                default:
                    throw Invalid();
            }

            return new(name, basePreset, schedulingDesk, landing, parsedGroups.ToArray());
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw Invalid();
        }
    }

    public static UnavailablePerspectiveEntry[] FindUnavailableEntries(
        JsonElement definition,
        IEnumerable<string> permissions,
        IEnumerable<string> blotterViews)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var views = blotterViews.ToHashSet(StringComparer.Ordinal);
        var canReadBlotter = All(held, "ReadMarketData", "ReadTrades");
        var unavailable = new List<UnavailablePerspectiveEntry>();

        if (!definition.TryGetProperty("sidebar", out var sidebar) || !sidebar.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return [];

        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in entries.EnumerateArray())
            {
                var kind = entry.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                if (kind == "page" && entry.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    var id = idProp.GetString()!;
                    if (!PagesById.TryGetValue(id, out var reg))
                        unavailable.Add(new("page", id, null, id, "page_unavailable"));
                    else if (!reg.Allowed(held))
                        unavailable.Add(new("page", id, null, reg.Label, "permission_unavailable"));
                }
                else if (kind == "blotter_view" && entry.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                {
                    var name = nameProp.GetString()!;
                    if (!canReadBlotter)
                        unavailable.Add(new("blotter_view", null, name, name, "permission_unavailable"));
                    else if (!views.Contains(name))
                        unavailable.Add(new("blotter_view", null, name, name, "blotter_view_missing"));
                }
            }
        }
        return unavailable.ToArray();
    }

    private static string PageLabelForDesk(string pageId, string? schedulingDesk) =>
        pageId == "physical-operations" && schedulingDesk == "lng"
            ? "Cargoes"
            : PagesById.TryGetValue(pageId, out var reg) ? reg.Label : pageId;

    private static string? TryText(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    public static JsonObject BuildSavePreview(
        JsonNode? body,
        IEnumerable<string> permissions,
        IEnumerable<string> blotterViews,
        string? existingName = null,
        bool? targetFound = null,
        bool? versionMatches = null)
    {
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var views = blotterViews.ToHashSet(StringComparer.Ordinal);
        var canReadBlotter = All(held, "ReadMarketData", "ReadTrades");
        var obj = body as JsonObject ?? throw new ToolRefusal("tool_arguments_invalid");
        var defNode = obj["definition"] ?? throw new ToolRefusal("tool_arguments_invalid");
        var defElement = JsonSerializer.Deserialize<JsonElement>(defNode.ToJsonString());

        var idText = TryText(obj["id"]);
        var action = !string.IsNullOrEmpty(idText) ? "update" : "create";
        var activate = obj["activate"] is JsonValue actVal && actVal.TryGetValue<bool>(out var actBool) && actBool;
        var name = defElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
        var deskCode = defElement.TryGetProperty("schedulingDesk", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        var deskLabel = deskCode is not null && DeskLabels.TryGetValue(deskCode, out var dl) ? dl : null;

        var includedPageIds = new HashSet<string>(StringComparer.Ordinal);
        var unauthorizedPages = new JsonArray();
        var missingBlotterViews = new JsonArray();
        var groupsArray = new JsonArray();

        if (defElement.TryGetProperty("sidebar", out var sidebar) && sidebar.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                var label = group.TryGetProperty("label", out var gl) && gl.ValueKind == JsonValueKind.String ? gl.GetString()! : "";
                var entryLabels = new JsonArray();
                if (group.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in entries.EnumerateArray())
                    {
                        var kind = entry.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                        if (kind == "page" && entry.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                        {
                            var pid = idProp.GetString()!;
                            includedPageIds.Add(pid);
                            var pageLabel = PageLabelForDesk(pid, deskCode);
                            entryLabels.Add(pageLabel);
                            if (!PagesById.TryGetValue(pid, out var reg) || !reg.Allowed(held))
                                unauthorizedPages.Add(pageLabel);
                        }
                        else if (kind == "blotter_view" && entry.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String)
                        {
                            var viewName = vn.GetString()!;
                            entryLabels.Add($"Blotter view: {viewName}");
                            if (!canReadBlotter || !views.Contains(viewName))
                                missingBlotterViews.Add(viewName);
                        }
                    }
                }
                groupsArray.Add(new JsonObject { ["label"] = label, ["entries"] = entryLabels });
            }
        }

        string landingLabel = "";
        if (defElement.TryGetProperty("landing", out var landing) && landing.ValueKind == JsonValueKind.Object)
        {
            var lk = landing.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (lk == "page" && landing.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String)
                landingLabel = PageLabelForDesk(t.GetString()!, deskCode);
            else if (lk == "blotter_view" && landing.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String)
                landingLabel = $"Blotter view: {vn.GetString()!}";
        }

        var hiddenPages = new JsonArray();
        foreach (var page in AvailablePages(held))
        {
            if (!includedPageIds.Contains(page.Id))
                hiddenPages.Add(page.Label);
        }

        var preview = new JsonObject
        {
            ["action"] = action,
            ["name"] = name,
            ["activate"] = activate,
            ["schedulingDesk"] = deskLabel,
            ["landing"] = landingLabel,
            ["groups"] = groupsArray,
            ["hiddenPages"] = hiddenPages,
            ["missingBlotterViews"] = missingBlotterViews,
            ["unauthorizedPages"] = unauthorizedPages,
            ["note"] = ReviewNote,
        };
        if (existingName is not null) preview["existingName"] = existingName;
        if (targetFound is not null) preview["targetFound"] = targetFound.Value;
        if (versionMatches is not null) preview["versionMatches"] = versionMatches.Value;
        return preview;
    }

    private static async Task<string[]> ReadPermissions(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = ScheduleStore.Command(connection, "SELECT security.current_permissions()");
        return (string[]?)await cmd.ExecuteScalarAsync(ct) ?? [];
    }

    private static async Task RequireIdentity(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM security.perspective_identity()", connection);
        if (await cmd.ExecuteScalarAsync(ct) is null) throw new PreviewDeniedException();
    }

    private static async Task LockIdentity(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var guard = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(tenant_id::text||workspace_id::text||principal_id::text||'perspective',0)) FROM security.perspective_identity()",
            connection);
        await using var reader = await guard.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new PreviewDeniedException();
    }

    private static async Task<string[]> ReadBlotterViewNames(NpgsqlConnection connection, HashSet<string> held, CancellationToken ct)
    {
        if (!All(held, "ReadMarketData", "ReadTrades")) return [];
        await using var cmd = new NpgsqlCommand("SELECT name FROM presentation.table_views WHERE table_key='blotter' ORDER BY name", connection);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await reader.ReadAsync(ct)) names.Add(reader.GetString(0));
        return names.ToArray();
    }

    private sealed record SelectionRow(Guid? Version, string SelectedKind, string? PresetCode, Guid? PerspectiveId);

    private static async Task<SelectionRow> ReadSelection(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT version, selected_kind, preset_code, perspective_id FROM presentation.perspective_selection",
            connection);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(null, "preset", "all", null);
        return new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static JsonElement Serialize<T>(T value) => JsonSerializer.SerializeToElement(value, Web);

    private static object SerializePreset(PerspectivePreset preset) => new
    {
        code = preset.Code,
        name = preset.Name,
        schedulingDesk = preset.SchedulingDesk,
        landing = preset.Landing is null
            ? null
            : preset.Landing.Kind == "page"
                ? (object)new { kind = "page", target = preset.Landing.Target }
                : new { kind = "blotter_view", name = preset.Landing.Name },
        sidebar = new
        {
            groups = preset.Groups.Select(g => new
            {
                label = g.Label,
                entries = g.Entries.Select(e => e.Kind == "page"
                    ? (object)new { kind = "page", id = e.Id }
                    : new { kind = "blotter_view", name = e.Name }).ToArray()
            }).ToArray()
        }
    };

    public static async Task<JsonElement> Catalog(NpgsqlConnection connection, CancellationToken ct)
    {
        await RequireIdentity(connection, ct);
        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var blotterViews = await ReadBlotterViewNames(connection, held, ct);
        var pages = AvailablePages(held);
        var presets = BuiltInPresets(held);
        var selection = await ReadSelection(connection, ct);

        var items = new List<object>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT id, version, definition::text FROM presentation.perspectives ORDER BY lower(name), id",
            connection))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var def = Parse(reader.GetString(2));
                items.Add(new
                {
                    id = reader.GetGuid(0),
                    version = reader.GetGuid(1),
                    definition = def,
                    unavailableEntries = FindUnavailableEntries(def, held, blotterViews),
                });
            }
        }

        // Recheck identity at end of read so expiring context/grants cannot return stale or empty catalog data.
        await RequireIdentity(connection, ct);

        string? selectionUnavailable = null;
        if (selection.SelectedKind == "preset" && !presets.Any(p => p.Code == selection.PresetCode))
            selectionUnavailable = "preset_unavailable";

        return Serialize(new
        {
            pages,
            blotterViews,
            presets = presets.Select(SerializePreset).ToArray(),
            perspectives = items,
            selection = new
            {
                version = selection.Version,
                selectedKind = selection.SelectedKind,
                presetCode = selection.PresetCode,
                perspectiveId = selection.PerspectiveId,
            },
            selectionUnavailable,
            limits = new
            {
                maxPerspectives = MaxPerspectives,
                maxGroups = MaxGroups,
                maxEntriesPerGroup = MaxEntriesPerGroup,
                maxNameLength = MaxNameLength,
                maxGroupLabelLength = MaxGroupLabelLength,
            }
        });
    }

    private static async Task<JsonElement?> CheckReplay(
        NpgsqlConnection connection,
        Guid requestId,
        string operation,
        string canonicalHashSql,
        Action<NpgsqlParameterCollection> bindHashParams,
        CancellationToken ct)
    {
        await using var prior = new NpgsqlCommand($"""
            WITH body AS (SELECT {canonicalHashSql} AS hash)
            SELECT r.operation = $2 AND r.body_hash = body.hash, r.response::text
            FROM body
            JOIN presentation.perspective_requests r ON r.request_id = $1
            """, connection);
        prior.Parameters.AddWithValue(requestId);
        prior.Parameters.AddWithValue(operation);
        bindHashParams(prior.Parameters);
        string? stored = null;
        await using (var reader = await prior.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            if (!reader.GetBoolean(0)) throw RequestConflict();
            stored = reader.GetString(1);
        }
        await RequireIdentity(connection, ct);
        return Parse(stored);
    }

    private static async Task EnsureStoredJsonbWithinLimit(NpgsqlConnection connection, string rawDefinition, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT octet_length($1::jsonb::text)", connection);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
        if ((int)(await cmd.ExecuteScalarAsync(ct))! > MaxBytes)
            throw Invalid($"A perspective definition may be at most {MaxBytes} bytes.");
    }

    public static async Task<JsonElement> Save(NpgsqlConnection connection, SavePerspectiveRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw Invalid("Supply a valid request id.");
        if (request.Id == Guid.Empty || request.ExpectedVersion == Guid.Empty) throw Invalid();
        if ((request.Id is null) != (request.ExpectedVersion is null))
            throw Invalid("Supply both id and expectedVersion when updating an existing perspective, or omit both when creating one.");

        var rawDefinition = request.Definition.GetRawText();
        if (SafeUtf8ByteCount(rawDefinition) > MaxBytes)
            throw Invalid($"A perspective definition may be at most {MaxBytes} bytes.");
        var activate = request.Activate == true;

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);

        // D238: check first-outcome replay BEFORE mutable state (permissions, Blotter views, versions) so
        // retrying an already-committed request after a lost reply still returns its exact original outcome.
        var replay = await CheckReplay(
            connection,
            request.RequestId,
            "save",
            "sha256(convert_to(jsonb_build_array('save', $3::text, $4::text, $5::boolean, $6::jsonb)::text, 'UTF8'))",
            p =>
            {
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Id ?? DBNull.Value });
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.ExpectedVersion ?? DBNull.Value });
                p.AddWithValue(activate);
                p.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
            },
            ct);
        if (replay is not null) return replay.Value;

        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        var blotterViews = await ReadBlotterViewNames(connection, held, ct);
        var parsed = ValidateDefinition(request.Definition, held, blotterViews);
        await EnsureStoredJsonbWithinLimit(connection, rawDefinition, ct);

        Guid savedId;
        Guid savedVersion = Guid.NewGuid();
        string savedDefText;

        if (request.Id is null)
        {
            await using (var countCmd = new NpgsqlCommand("SELECT count(*) FROM presentation.perspectives", connection))
            {
                if ((long)(await countCmd.ExecuteScalarAsync(ct))! >= MaxPerspectives) throw Limit();
            }
            await using (var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE lower(name) = lower($1)", connection))
            {
                dupCmd.Parameters.AddWithValue(parsed.Name);
                if (await dupCmd.ExecuteScalarAsync(ct) is not null) throw NameConflict();
            }

            savedId = Guid.NewGuid();
            await using var insertCmd = new NpgsqlCommand("""
                INSERT INTO presentation.perspectives(tenant_id, workspace_id, principal_id, id, name, version, definition)
                SELECT tenant_id, workspace_id, principal_id, $1, $2, $3, $4 FROM security.perspective_identity()
                RETURNING definition::text
                """, connection);
            insertCmd.Parameters.AddWithValue(savedId);
            insertCmd.Parameters.AddWithValue(parsed.Name);
            insertCmd.Parameters.AddWithValue(savedVersion);
            insertCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
            savedDefText = (string)(await insertCmd.ExecuteScalarAsync(ct) ?? throw new PreviewDeniedException());
        }
        else
        {
            savedId = request.Id.Value;
            await using (var existingCmd = new NpgsqlCommand("SELECT version FROM presentation.perspectives WHERE id = $1", connection))
            {
                existingCmd.Parameters.AddWithValue(savedId);
                var currentVersion = await existingCmd.ExecuteScalarAsync(ct) as Guid?;
                if (currentVersion is null || currentVersion != request.ExpectedVersion) throw Conflict();
            }
            await using (var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id <> $1 AND lower(name) = lower($2)", connection))
            {
                dupCmd.Parameters.AddWithValue(savedId);
                dupCmd.Parameters.AddWithValue(parsed.Name);
                if (await dupCmd.ExecuteScalarAsync(ct) is not null) throw NameConflict();
            }

            await using var updateCmd = new NpgsqlCommand("""
                UPDATE presentation.perspectives
                SET name = $1, version = $2, definition = $3
                WHERE id = $4 AND version = $5
                RETURNING definition::text
                """, connection);
            updateCmd.Parameters.AddWithValue(parsed.Name);
            updateCmd.Parameters.AddWithValue(savedVersion);
            updateCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
            updateCmd.Parameters.AddWithValue(savedId);
            updateCmd.Parameters.AddWithValue(request.ExpectedVersion!.Value);
            savedDefText = await updateCmd.ExecuteScalarAsync(ct) as string ?? throw Conflict();
        }

        SelectionRow? selection = null;
        if (activate)
        {
            selection = await UpsertSelection(connection, "personal", null, savedId, ct);
        }

        var responseObj = Serialize(new
        {
            id = savedId,
            version = savedVersion,
            definition = Parse(savedDefText),
            unavailableEntries = Array.Empty<UnavailablePerspectiveEntry>(),
            activated = activate,
            selection = selection is null ? null : new
            {
                version = selection.Version,
                selectedKind = selection.SelectedKind,
                presetCode = selection.PresetCode,
                perspectiveId = selection.PerspectiveId,
            }
        });

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'save',
                   sha256(convert_to(jsonb_build_array('save', $2::text, $3::text, $4::boolean, $5::jsonb)::text, 'UTF8')),
                   $6
            FROM security.perspective_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Id ?? DBNull.Value });
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.ExpectedVersion ?? DBNull.Value });
        receiptCmd.Parameters.AddWithValue(activate);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, rawDefinition);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    private static async Task<SelectionRow> UpsertSelection(
        NpgsqlConnection connection,
        string selectedKind,
        string? presetCode,
        Guid? perspectiveId,
        CancellationToken ct)
    {
        var nextVersion = Guid.NewGuid();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_selection(tenant_id, workspace_id, principal_id, selected_kind, preset_code, perspective_id, version)
            SELECT tenant_id, workspace_id, principal_id, $1, $2, $3, $4 FROM security.perspective_identity()
            ON CONFLICT (tenant_id, workspace_id, principal_id)
            DO UPDATE SET selected_kind = excluded.selected_kind,
                          preset_code = excluded.preset_code,
                          perspective_id = excluded.perspective_id,
                          version = excluded.version
            RETURNING version, selected_kind, preset_code, perspective_id
            """, connection);
        cmd.Parameters.AddWithValue(selectedKind);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)presetCode ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)perspectiveId ?? DBNull.Value });
        cmd.Parameters.AddWithValue(nextVersion);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new PreviewDeniedException();
        return new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    public static async Task<JsonElement> Delete(NpgsqlConnection connection, DeletePerspectiveRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.Id == Guid.Empty || request.ExpectedVersion == Guid.Empty)
            throw Invalid();

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);

        var replay = await CheckReplay(
            connection,
            request.RequestId,
            "delete",
            "sha256(convert_to(jsonb_build_array('delete', $3::text, $4::text)::text, 'UTF8'))",
            p =>
            {
                p.AddWithValue(request.Id);
                p.AddWithValue(request.ExpectedVersion);
            },
            ct);
        if (replay is not null) return replay.Value;

        await using (var checkCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id = $1 AND version = $2", connection))
        {
            checkCmd.Parameters.AddWithValue(request.Id);
            checkCmd.Parameters.AddWithValue(request.ExpectedVersion);
            if (await checkCmd.ExecuteScalarAsync(ct) is null) throw Conflict();
        }

        var currentSelection = await ReadSelection(connection, ct);
        if (currentSelection.SelectedKind == "personal" && currentSelection.PerspectiveId == request.Id)
        {
            currentSelection = await UpsertSelection(connection, "preset", "all", null, ct);
        }

        await using (var delCmd = new NpgsqlCommand("DELETE FROM presentation.perspectives WHERE id = $1 AND version = $2", connection))
        {
            delCmd.Parameters.AddWithValue(request.Id);
            delCmd.Parameters.AddWithValue(request.ExpectedVersion);
            if (await delCmd.ExecuteNonQueryAsync(ct) != 1) throw Conflict();
        }

        var responseObj = Serialize(new
        {
            deleted = true,
            id = request.Id,
            selection = new
            {
                version = currentSelection.Version,
                selectedKind = currentSelection.SelectedKind,
                presetCode = currentSelection.PresetCode,
                perspectiveId = currentSelection.PerspectiveId,
            }
        });

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'delete',
                   sha256(convert_to(jsonb_build_array('delete', $2::text, $3::text)::text, 'UTF8')),
                   $4
            FROM security.perspective_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.AddWithValue(request.Id);
        receiptCmd.Parameters.AddWithValue(request.ExpectedVersion);
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    public static async Task<JsonElement> Select(NpgsqlConnection connection, SelectPerspectiveRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw Invalid("Supply a valid request id.");
        EnsureValidText(request.SelectedKind);
        EnsureValidText(request.PresetCode);

        await LockIdentity(connection, ct);
        await RequireIdentity(connection, ct);

        // D238: replay before checking mutable presets/perspectives so a retry returns its recorded outcome.
        var replay = await CheckReplay(
            connection,
            request.RequestId,
            "select",
            "sha256(convert_to(jsonb_build_array('select', $3::text, $4::text, $5::text)::text, 'UTF8'))",
            p =>
            {
                p.AddWithValue(request.SelectedKind);
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)request.PresetCode ?? DBNull.Value });
                p.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.PerspectiveId ?? DBNull.Value });
            },
            ct);
        if (replay is not null) return replay.Value;

        var permissions = await ReadPermissions(connection, ct);
        var presets = BuiltInPresets(permissions);

        if (request.SelectedKind == "preset")
        {
            if (request.PerspectiveId is not null || string.IsNullOrEmpty(request.PresetCode) || !presets.Any(p => p.Code == request.PresetCode))
                throw Invalid("Choose an available built-in perspective preset.");
        }
        else if (request.SelectedKind == "personal")
        {
            if (request.PresetCode is not null || request.PerspectiveId is null || request.PerspectiveId == Guid.Empty)
                throw Invalid("Choose one of your saved personal perspectives.");
            await using var existsCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id = $1", connection);
            existsCmd.Parameters.AddWithValue(request.PerspectiveId.Value);
            if (await existsCmd.ExecuteScalarAsync(ct) is null)
                throw Invalid("That personal perspective was not found.");
        }
        else
        {
            throw Invalid();
        }

        var saved = await UpsertSelection(connection, request.SelectedKind, request.PresetCode, request.PerspectiveId, ct);
        var responseObj = Serialize(new
        {
            version = saved.Version,
            selectedKind = saved.SelectedKind,
            presetCode = saved.PresetCode,
            perspectiveId = saved.PerspectiveId,
        });

        await using var receiptCmd = new NpgsqlCommand("""
            INSERT INTO presentation.perspective_requests(tenant_id, workspace_id, principal_id, request_id, operation, body_hash, response)
            SELECT tenant_id, workspace_id, principal_id, $1, 'select',
                   sha256(convert_to(jsonb_build_array('select', $2::text, $3::text, $4::text)::text, 'UTF8')),
                   $5
            FROM security.perspective_identity()
            """, connection);
        receiptCmd.Parameters.AddWithValue(request.RequestId);
        receiptCmd.Parameters.AddWithValue(request.SelectedKind);
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)request.PresetCode ?? DBNull.Value });
        receiptCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.PerspectiveId ?? DBNull.Value });
        receiptCmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, responseObj.GetRawText());
        if (await receiptCmd.ExecuteNonQueryAsync(ct) != 1) throw new PreviewDeniedException();

        return responseObj;
    }

    // Semantic validation at assistant proposal time so invalid, stale, or unauthorized perspective drafts are refused immediately.
    public static async Task ValidateProposal(
        NpgsqlConnection connection,
        string operationId,
        JsonNode? body,
        CancellationToken ct)
    {
        await RequireIdentity(connection, ct);
        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);
        try
        {
            if (operationId == "perspectives.save_v1")
            {
                var req = body?.Deserialize<SavePerspectiveRequest>(Web) ?? throw new ToolRefusal("tool_arguments_invalid");
                if (req.RequestId == Guid.Empty || req.Id == Guid.Empty || req.ExpectedVersion == Guid.Empty)
                    throw new ToolRefusal("tool_arguments_invalid");
                if ((req.Id is null) != (req.ExpectedVersion is null))
                    throw new ToolRefusal("tool_arguments_invalid");
                var blotterViews = await ReadBlotterViewNames(connection, held, ct);
                var parsed = ValidateDefinition(req.Definition, held, blotterViews);
                await EnsureStoredJsonbWithinLimit(connection, req.Definition.GetRawText(), ct);
                if (req.Id is Guid existingId)
                {
                    await using var cmd = new NpgsqlCommand("SELECT version FROM presentation.perspectives WHERE id = $1", connection);
                    cmd.Parameters.AddWithValue(existingId);
                    var currentVersion = await cmd.ExecuteScalarAsync(ct) as Guid?;
                    if (currentVersion is null || currentVersion != req.ExpectedVersion)
                        throw new ToolRefusal("tool_arguments_invalid");
                    await using var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id <> $1 AND lower(name) = lower($2)", connection);
                    dupCmd.Parameters.AddWithValue(existingId);
                    dupCmd.Parameters.AddWithValue(parsed.Name);
                    if (await dupCmd.ExecuteScalarAsync(ct) is not null)
                        throw new ToolRefusal("tool_arguments_invalid");
                }
                else
                {
                    await using var countCmd = new NpgsqlCommand("SELECT count(*) FROM presentation.perspectives", connection);
                    if ((long)(await countCmd.ExecuteScalarAsync(ct))! >= MaxPerspectives)
                        throw new ToolRefusal("tool_arguments_invalid");
                    await using var dupCmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE lower(name) = lower($1)", connection);
                    dupCmd.Parameters.AddWithValue(parsed.Name);
                    if (await dupCmd.ExecuteScalarAsync(ct) is not null)
                        throw new ToolRefusal("tool_arguments_invalid");
                }
            }
            else if (operationId == "perspectives.select_v1")
            {
                var req = body?.Deserialize<SelectPerspectiveRequest>(Web) ?? throw new ToolRefusal("tool_arguments_invalid");
                if (req.RequestId == Guid.Empty) throw new ToolRefusal("tool_arguments_invalid");
                EnsureValidText(req.SelectedKind);
                EnsureValidText(req.PresetCode);
                var presets = BuiltInPresets(held);
                if (req.SelectedKind == "preset")
                {
                    if (req.PerspectiveId is not null || string.IsNullOrEmpty(req.PresetCode) || !presets.Any(p => p.Code == req.PresetCode))
                        throw new ToolRefusal("tool_arguments_invalid");
                }
                else if (req.SelectedKind == "personal")
                {
                    if (req.PresetCode is not null || req.PerspectiveId is null || req.PerspectiveId == Guid.Empty)
                        throw new ToolRefusal("tool_arguments_invalid");
                    await using var cmd = new NpgsqlCommand("SELECT 1 FROM presentation.perspectives WHERE id = $1", connection);
                    cmd.Parameters.AddWithValue(req.PerspectiveId.Value);
                    if (await cmd.ExecuteScalarAsync(ct) is null) throw new ToolRefusal("tool_arguments_invalid");
                }
                else
                {
                    throw new ToolRefusal("tool_arguments_invalid");
                }
            }
        }
        catch (Exception e) when (e is MarketDataException or JsonException)
        {
            throw new ToolRefusal("tool_arguments_invalid");
        }
    }

    // Attaches a structured, backend-validated plain-language summary for human review of assistant perspective proposals.
    public static async Task<JsonObject> DescribeReview(NpgsqlConnection connection, JsonObject review, CancellationToken ct)
    {
        if (TryText(review["page"]) != Page) return review;
        var operation = TryText(review["operation"]);
        var body = review["body"];
        var permissions = await ReadPermissions(connection, ct);
        var held = permissions.ToHashSet(StringComparer.Ordinal);

        if (operation == "perspectives.save_v1" && body is JsonObject saveObj)
        {
            var blotterViews = await ReadBlotterViewNames(connection, held, ct);
            string? existingName = null;
            bool? targetFound = null;
            bool? versionMatches = null;
            if (Guid.TryParse(TryText(saveObj["id"]), out var targetId))
            {
                await using var cmd = new NpgsqlCommand("SELECT name, version FROM presentation.perspectives WHERE id = $1", connection);
                cmd.Parameters.AddWithValue(targetId);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    existingName = reader.GetString(0);
                    var currentVersion = reader.GetGuid(1);
                    targetFound = true;
                    versionMatches = Guid.TryParse(TryText(saveObj["expectedVersion"]), out var expected) && expected == currentVersion;
                }
                else
                {
                    targetFound = false;
                }
            }
            review["perspectivePreview"] = BuildSavePreview(body, held, blotterViews, existingName, targetFound, versionMatches);
        }
        else if (operation == "perspectives.select_v1" && body is JsonObject obj)
        {
            var selectedKind = TryText(obj["selectedKind"]);
            if (selectedKind == "preset")
            {
                var code = TryText(obj["presetCode"]);
                var preset = BuiltInPresets(held).FirstOrDefault(p => p.Code == code);
                var displayName = preset?.Name ?? (code is not null && PresetNames.TryGetValue(code, out var knownName) ? knownName : "Unavailable preset");
                var landing = preset?.Landing is null
                    ? "Current page"
                    : preset.Landing.Kind == "page"
                        ? PageLabelForDesk(preset.Landing.Target!, preset.SchedulingDesk)
                        : $"Blotter view: {preset.Landing.Name}";
                review["perspectivePreview"] = new JsonObject
                {
                    ["action"] = "select",
                    ["kind"] = "Built-in preset",
                    ["name"] = displayName,
                    ["available"] = preset is not null,
                    ["landing"] = landing,
                    ["note"] = ReviewNote,
                };
            }
            else if (selectedKind == "personal" && Guid.TryParse(TryText(obj["perspectiveId"]), out var pid))
            {
                string? name = null;
                string? defText = null;
                await using (var cmd = new NpgsqlCommand("SELECT name, definition::text FROM presentation.perspectives WHERE id = $1", connection))
                {
                    cmd.Parameters.AddWithValue(pid);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        name = reader.GetString(0);
                        defText = reader.GetString(1);
                    }
                }
                string landing = "Current page";
                if (defText is not null)
                {
                    var def = Parse(defText);
                    var deskCode = def.TryGetProperty("schedulingDesk", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    if (def.TryGetProperty("landing", out var l) && l.ValueKind == JsonValueKind.Object)
                    {
                        var lk = l.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                        if (lk == "page" && l.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String)
                            landing = PageLabelForDesk(t.GetString()!, deskCode);
                        else if (lk == "blotter_view" && l.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String)
                            landing = $"Blotter view: {vn.GetString()!}";
                    }
                }
                review["perspectivePreview"] = new JsonObject
                {
                    ["action"] = "select",
                    ["kind"] = "Personal perspective",
                    ["name"] = name ?? "Unavailable personal perspective",
                    ["available"] = name is not null,
                    ["landing"] = landing,
                    ["note"] = ReviewNote,
                };
            }
        }
        return review;
    }
}
