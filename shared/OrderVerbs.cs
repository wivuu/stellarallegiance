using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Shared;

// What an order tells its ship to do. The numbers are Allegiance's command ids (c_cidAttack .. c_cidJoin).
public enum OrderVerb : byte
{
    Auto = 0, // whatever suits the target
    Attack = 1,
    Capture = 2,
    Defend = 3,
    PickUp = 4,
    GoTo = 5,
    Repair = 6,
    Join = 7,
}

public static class OrderVerbs
{
    public static readonly OrderVerb[] Choices =
    [
        OrderVerb.Attack,
        OrderVerb.Capture,
        OrderVerb.Defend,
        OrderVerb.PickUp,
        OrderVerb.GoTo,
        OrderVerb.Repair,
        OrderVerb.Join,
    ];

    // targetKind as in OrderMessage.
    public static OrderVerb Default(byte targetKind, bool friendly, bool pod) =>
        targetKind switch
        {
            PilotOrderMessage.KindShip when friendly && pod => OrderVerb.PickUp,
            PilotOrderMessage.KindShip or PilotOrderMessage.KindBase => friendly ? OrderVerb.Defend : OrderVerb.Attack,
            _ => OrderVerb.GoTo,
        };

    // Does the verb make sense for such a target?
    public static bool Fits(OrderVerb verb, byte targetKind, bool friendly, bool pod)
    {
        bool ship = targetKind == PilotOrderMessage.KindShip,
            station = targetKind == PilotOrderMessage.KindBase;
        return verb switch
        {
            OrderVerb.Auto or OrderVerb.GoTo => true,
            OrderVerb.Attack => (ship || station) && !friendly,
            OrderVerb.Capture => station && !friendly,
            OrderVerb.Defend => friendly || !(ship || station),
            OrderVerb.PickUp => ship && friendly && pod,
            OrderVerb.Repair => (ship && !pod || station) && friendly,
            OrderVerb.Join => ship && friendly && !pod,
            _ => false,
        };
    }

    // The verb to use: the one asked for, or the default when it makes no sense there.
    public static OrderVerb Resolve(OrderVerb asked, byte targetKind, bool friendly, bool pod) =>
        asked != OrderVerb.Auto && Fits(asked, targetKind, friendly, pod) ? asked : Default(targetKind, friendly, pod);

    public static string NameOf(OrderVerb verb) =>
        verb switch
        {
            OrderVerb.Attack => "Attack",
            OrderVerb.Capture => "Capture",
            OrderVerb.Defend => "Defend",
            OrderVerb.PickUp => "Pick up",
            OrderVerb.GoTo => "Go to",
            OrderVerb.Repair => "Repair",
            OrderVerb.Join => "Join",
            _ => "Best fit",
        };
}
