namespace StellarAllegiance.Ui;

// Stands in for the client's, which needs Godot. LoadoutState only asks it these two things, and no pilot here has any.
public sealed class CapturedParts
{
    public bool Has(byte kind, uint itemId) => false;

    public void Forget() { }
}
