using System.IO;
using System.Text.Json;
using EveSharper.Transfer;

namespace CharacterTransfer;

internal static class PilotSnapshot
{
    internal static TransferPilot From(PreparedPilot pilot, string world)
    {
        var retail = pilot.RetailEndpoints;
        var character = retail is null ? pilot.Character : retail["public"];
        var ship = retail is null ? character : retail["ship"];
        var location = retail is null ? character : retail["location"];
        if (pilot.Skills is not JsonElement skills || pilot.Unavailable.Overlaps(["skills","assets","blueprints","implants","wallet","ship","location","attributes","public"]))
            throw new InvalidDataException("The selected pilot lacks a complete required section.");
        if (pilot.BlueprintResearch.Count != 0)
            throw new InvalidDataException("Blueprint research needs a destination mapping before this pilot can be imported.");
        var attributes = retail is null ? character.GetProperty("characterAttributes") : retail["attributes"];
        var money = retail is not null ? retail["wallet"] : pilot.Extra.TryGetValue("wallet", out var ledger)
            ? ledger.GetProperty("wallet").GetProperty("balance") : character.GetProperty("balance");
        decimal cents = money.GetDecimal() * 100;
        if (decimal.Truncate(cents) != cents) throw new InvalidDataException("Wallet has sub-cent precision.");
        var names = new Dictionary<long,string>();
        if (retail is not null && retail.TryGetValue("asset_names", out var labels))
            foreach (var label in labels.EnumerateArray()) names[label.GetProperty("item_id").GetInt64()] = label.GetProperty("name").GetString()!;
        long shipId = ship.GetProperty(retail is null ? "shipID" : "ship_item_id").GetInt64();
        var assets = pilot.Items.Select(row => {
            long id = row.GetProperty("itemID").GetInt64();
            if (row.GetProperty("ownerID").GetInt64() != pilot.Identity.Id) throw new InvalidDataException("Asset owner differs from selected pilot.");
            long quantity = row.GetProperty(retail is null ? "stacksize" : "quantity").GetInt64();
            bool singleton = retail is null ? row.GetProperty("singleton").GetInt32() switch {0 => false, 1 => true, _ => throw new InvalidDataException("Unsupported singleton state.")} : row.GetProperty("isSingleton").GetBoolean();
            string? name = names.GetValueOrDefault(id);
            if (retail is null && row.TryGetProperty("itemName", out var itemName)) name = itemName.GetString();
            if (id == shipId && ship.TryGetProperty(retail is null ? "shipName" : "ship_name", out var shipName)) name = shipName.GetString();
            return new TransferAsset(id, row.GetProperty("typeID").GetInt64(), row.GetProperty("locationID").GetInt64(),
                row.GetProperty(retail is null ? "flagID" : "locationFlag").ToString(), quantity, singleton, name);
        }).OrderBy(a=>a.Id).ToArray();
        long Field(string native, string esi) => character.GetProperty(retail is null ? native : esi).GetInt64();
        double Attribute(string key) => attributes.GetProperty(key).GetDouble();
        var implants = pilot.Character.GetProperty("implants").EnumerateArray().Select(i=>i.GetProperty("typeID").GetInt64()).Order().ToArray();
        return new(1, retail is null ? "world/" + world : "tranquility", pilot.Identity.Id, pilot.Name, Field("bloodlineID","bloodline_id"),
            Field("raceID","race_id"), retail is null ? character.GetProperty("gender").GetInt32() : character.GetProperty("gender").GetString() switch {
                "male" => 1, "female" => 0, _ => throw new InvalidDataException("Missing gender.") }, Field("corporationID","corporation_id"),
            location.GetProperty(retail is null ? "stationID" : "station_id").GetInt64(), shipId,
            ship.GetProperty(retail is null ? "shipTypeID" : "ship_type_id").GetInt64(), checked((long)cents), pilot.Character.GetProperty("freeSkillPoints").GetInt64(),
            new(Attribute("charisma"),Attribute("intelligence"),Attribute("memory"),Attribute("perception"),Attribute("willpower")),
            skills.EnumerateObject().Select(s => new TransferSkill(s.Value.GetProperty("typeID").GetInt64(), s.Value.GetProperty("trainedSkillLevel").GetInt32(),
                s.Value.GetProperty("trainedSkillPoints").GetInt64())).OrderBy(s=>s.Type).ToArray(), assets, implants);
    }
}
