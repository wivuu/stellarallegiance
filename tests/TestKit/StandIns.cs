using SimServer.Content;
using StellarAllegiance.Shared;

namespace TestKit;

// Loadouts no stock hull has, for tests about how a part works rather than who may carry it.
public static class StandIns
{
    // Only the stealth hulls and two capital ships can cloak: this gives the Scout a cloak slot that starts empty.
    public static void CloakableScout(ContentSet content)
    {
        var scout = content.Ships.First(d => d.ClassId == FlightModel.ClassScout);
        scout.AllowedEquipment = scout
            .AllowedEquipment.Union(
                content.Equipment.Where(e => e.Slot == EquipmentDef.SlotCloak).Select(e => e.EquipmentId)
            )
            .Order()
            .ToArray();
    }
}
