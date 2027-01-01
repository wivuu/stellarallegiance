// The one thing TeamStateStore.CheckSpawnGate needs from the def registry: what a launch costs. Narrowing
// it to this interface keeps the store free of any dependency on the Godot DefRegistry node, so the store
// is a pure, headless-testable POCO. DefRegistry is the production implementation.
public interface IShipCostSource
{
    // Credits to launch hull `cls` with what its pilot has loaded; 0 if the def is unknown (defers the gate to the server).
    int LaunchCost(byte team, byte cls, TeamStateStore teams);
}
