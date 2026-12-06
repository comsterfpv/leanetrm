using System.Text.Json;
using OpenEtrm.Api;
using OpenEtrm.MarketData;

internal static class CrudeParcelCostApiChecks
{
    public static void Run()
    {
        var id = Guid.NewGuid();
        var command = JsonSerializer.SerializeToElement(new { kind = "accept_book", coverageId = id, evidence = "  Synthetic approval  " });
        var normalized = CrudeParcelCostCommands.Normalize(command);
        if (normalized.GetProperty("evidence").GetString() != "Synthetic approval") throw new InvalidOperationException("Canonical evidence");
        foreach (var json in new[] {
            "{}", "null", "[]",
            "{\"kind\":\"accept_book\",\"coverageId\":null,\"evidence\":\"x\"}",
            "{\"kind\":\"accept_book\",\"coverageId\":\""+id+"\",\"evidence\":\"x\",\"actorId\":\""+id+"\"}",
            "{\"kind\":\"accept_book\",\"coverageId\":\""+id+"\",\"evidence\":\"x\",\"kind\":\"accept_book\"}"
        })
        {
            try { CrudeParcelCostCommands.Normalize(JsonDocument.Parse(json).RootElement); }
            catch (MarketDataException e) when (e.Code == "crude_cost_input") { continue; }
            throw new InvalidOperationException("Expected closed-schema refusal: " + json);
        }
        Console.WriteLine("PASS parcel cost API closed command schemas and authenticated identity boundary");
    }
}
