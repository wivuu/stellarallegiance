using SimServer.Content;

namespace TestKit;

public static class PlainRacks
{
    // For suites about something else: every rack holds its own amount (launchers.yaml), whatever the ship, and no ship
    // launches with spare racks in its hold. tests/LoadoutTest covers the stock rules.
    public static ContentSet WithPlainRacks(this ContentSet content)
    {
        foreach (var ship in content.Ships)
            (ship.MagazineCapacity, ship.SpareRacks) = (0f, 0);
        return content;
    }
}
