using System.Text.Json;

namespace Ro3Emu.Server.Data.Config;

[ConfigTable("WarehouseConfig")]
public readonly partial record struct WarehouseConfig(JsonElement Row)
{
    internal (int Asset, long Amount) UnlockPrice()
    {
        if (Price == "0") return (0, 0);
        var fields = Price.Split('=');
        var style = System.Globalization.NumberStyles.None;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (fields.Length != 2 || !int.TryParse(fields[0], style, culture, out int asset) || asset <= 0 ||
            !long.TryParse(fields[1], style, culture, out long amount) || amount <= 0)
            throw new InvalidDataException($"Invalid WarehouseConfig price for tab {Id}.");
        return (asset, amount);
    }

    [ConfigField("_iID")] public partial long Id { get; }
    [ConfigField("_iWarehouseGrid")] public partial long Capacity { get; }
    [ConfigField("_kPrice")] public partial string Price { get; }
}
