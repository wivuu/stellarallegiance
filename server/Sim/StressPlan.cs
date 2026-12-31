using System.Globalization;

namespace SimServer.Sim;

/// <summary>
/// What a stress run puts into the match (--stress / SIM_STRESS), as comma-separated settings, for example
/// "ships=100,move=1,fire=1,kill=20@6". Never set in normal play. The stress-test skill drives it.
/// </summary>
public sealed record StressPlan
{
    public int Ships { get; private init; }
    public float At { get; private init; } = 25f; // match seconds before anything appears: the client has settled by then
    public bool Move { get; private init; } // fly in circles; otherwise they hang in space facing each other
    public bool Fire { get; private init; }
    public bool Ordnance { get; private init; } // missiles, mines, chaff and probes, and wrecks drop salvage
    public float Spacing { get; private init; } = 60f;
    public (int Count, float Every) Kill { get; private init; } // this many ships blow up at once, every so many seconds
    public int Bases { get; private init; }
    public (int Count, float Every) BaseKill { get; private init; }

    public static StressPlan? Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return null;
        var plan = new StressPlan();
        foreach (string setting in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = setting.Split('=', 2);
            string value = parts.Length == 2 ? parts[1] : "1";
            plan = parts[0] switch
            {
                "ships" => plan with { Ships = (int)Number(value) },
                "at" => plan with { At = Number(value) },
                "move" => plan with { Move = Number(value) != 0f },
                "fire" => plan with { Fire = Number(value) != 0f },
                "ordnance" => plan with { Ordnance = Number(value) != 0f },
                "spacing" => plan with { Spacing = Number(value) },
                "kill" => plan with { Kill = Repeated(value) },
                "bases" => plan with { Bases = (int)Number(value) },
                "basekill" => plan with { BaseKill = Repeated(value) },
                _ => throw new FormatException($"unknown stress setting '{parts[0]}'"),
            };
        }
        return plan;

        static float Number(string text) => float.Parse(text, CultureInfo.InvariantCulture);

        static (int, float) Repeated(string text)
        {
            string[] parts = text.Split('@', 2);
            return ((int)Number(parts[0]), parts.Length == 2 ? Number(parts[1]) : 5f);
        }
    }
}
