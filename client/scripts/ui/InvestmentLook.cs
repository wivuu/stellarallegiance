using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// How an investment is shown: a word for what kind of thing it is, and its model or, where it has none, an icon.
public sealed record InvestmentLook(string Kind, string? Model = null, string Paint = "", Texture2D? Icon = null);

// Finds the look of what a side can buy. Nothing here goes by name: the tech that a piece of research grants leads to what
// needs it.
public sealed class InvestmentLooks(DefRegistry defs)
{
    // In the order of the factions library's GameAttribute.
    private static readonly (string Name, string For, Texture2D Icon)[] Attributes =
    [
        ("Top speed", "Every ship", UiIcons.Speed),
        ("Thrust", "Every ship", UiIcons.Thrust),
        ("Turn rate", "Every ship", UiIcons.Turn),
        ("Turn acceleration", "Every ship", UiIcons.Turn),
        ("Station armor", "Every base", UiIcons.Armor),
        ("Station repair", "Every base", UiIcons.Armor),
        ("Station shield", "Every base", UiIcons.Shield),
        ("Station shield recharge", "Every base", UiIcons.Shield),
        ("Ship armor", "Every ship", UiIcons.Armor),
        ("Ship shield", "Every ship", UiIcons.Shield),
        ("Ship shield recharge", "Every ship", UiIcons.Shield),
        ("Scan range", "Ships, bases and probes", UiIcons.Scan),
        ("Stealth", "Ships, bases and probes", UiIcons.Hidden), // the signature divides how far off the side is seen
        ("Max energy", "Every ship", UiIcons.Energy),
        ("Ammo gun range", "Every ammo gun", UiIcons.Range),
        ("Energy gun range", "Every energy gun", UiIcons.Range),
        ("Missile turn rate", "Every missile", UiIcons.Track),
        ("Mining rate", "Every miner", UiIcons.Mining),
        ("Mining yield", "Every miner", UiIcons.Ore),
        ("Mining capacity", "Every miner", UiIcons.Ore),
        ("Ripcord speed", "Every ship", MarkerIcons.Gate),
        ("Gun damage", "Every gun", UiIcons.Damage),
        ("Missile damage", "Every missile", UiIcons.Missile),
        ("Research cost", "All research", UiIcons.Ore),
        ("Research time", "All research", UiIcons.Time),
    ];

    // For the gallery.
    public static IEnumerable<(string Name, InvestmentLook Look)> AllAttributes =>
        Attributes.Select(a => (a.Name, new InvestmentLook(a.For, Icon: a.Icon)));

    private readonly Dictionary<DevelopmentDef, InvestmentLook?> _found = [];

    public static string AttributeName(byte attribute) =>
        attribute < Attributes.Length ? Attributes[attribute].Name : $"Attribute {attribute}";

    public InvestmentLook? OfBase(int type, string kind = "Base") =>
        type >= 0 && defs.GetBaseDef((byte)type) is { } b ? new(kind, PartPicture.OfBase(b.ModelName), b.Paint) : null;

    public InvestmentLook? OfHull(byte hull) => defs.TryGetShipDef(hull, out var s) ? Of(s) : null;

    private InvestmentLook Of(ShipClassDef s) =>
        new(
            s.OreCapacity > 0f || s.IsConstructor || defs.IsDroneHull(s.ClassId) ? "Drone" : "Ship",
            PartPicture.OfShip(s.ModelName),
            s.Paint
        );

    private static InvestmentLook Of(WeaponDef w) =>
        new(
            w.Kind switch
            {
                WeaponKind.Missile => "Missile",
                WeaponKind.Mine => "Mine",
                WeaponKind.Chaff => "Decoy",
                WeaponKind.Probe => "Probe",
                _ => "Gun",
            },
            PartPicture.OfWeapon(w)
        );

    private static InvestmentLook Of(EquipmentDef e) =>
        new(
            e.Slot switch
            {
                EquipmentDef.SlotShield => "Shield",
                EquipmentDef.SlotAfterburner => "Booster",
                _ => "Cloak",
            },
            PartPicture.PathOf(e.ModelName)
        );

    // `upgraded` = the base type an upgrade leads to; -1 when it is none.
    public InvestmentLook? OfResearch(DevelopmentDef dev, int upgraded)
    {
        if (!_found.TryGetValue(dev, out var look))
            _found[dev] = look = OfBase(upgraded, "Base upgrade")
                ?? (dev.Attributes is [var first, ..] && first.Attr < Attributes.Length ? OfAttribute(first.Attr) : null)
                ?? Given(dev)
                // What it opens may have to be researched in turn.
                ?? defs.AllDevelopments()
                    .Where(d => d != dev && Opens(dev, d.RequiredTechIdx))
                    .Select(Given)
                    .FirstOrDefault(l => l != null);
        return look;

        static InvestmentLook OfAttribute(byte attribute) =>
            new(Attributes[attribute].For, Icon: Attributes[attribute].Icon);
    }

    // What this research makes available; first of all what has the same name.
    private InvestmentLook? Given(DevelopmentDef dev) =>
        defs.AllShips()
            .Where(s => Opens(dev, s.RequiredTechIdx))
            .Select(s => (s.Name, Look: Of(s)))
            .Concat(defs.AllWeapons().Where(w => Opens(dev, w.RequiredTechIdx)).Select(w => (w.Name, Look: Of(w))))
            .Concat(defs.AllEquipment().Where(e => Opens(dev, e.RequiredTechIdx)).Select(e => (e.Name, Look: Of(e))))
            .Concat(
                defs.AllDrones()
                    .Where(d => Opens(dev, d.RequiredTechIdx))
                    .Select(d => (d.Name, Look: OfHull(d.ClassId)!))
                    .Where(d => d.Look != null)
            )
            .Concat(
                defs.AllStationCatalog()
                    .Where(s => Opens(dev, s.RequiredTechIdx))
                    .Select(s => (s.Name, Look: OfBase(s.BaseTypeId)!))
                    .Where(s => s.Look != null)
            )
            .Where(g => g.Look.Model != null)
            .OrderBy(g => g.Name == dev.Name ? 0 : 1) // keeps the order above among the rest
            .Select(g => g.Look)
            .FirstOrDefault();

    private static bool Opens(DevelopmentDef dev, ushort[] required) => required.Any(dev.GrantedTechIdx.Contains);
}

// The picture or the icon of an investment, in the middle of its space.
public sealed partial class InvestmentPicture : CenterContainer
{
    private readonly float _icon;
    private InvestmentLook? _look;

    // `icon` = how large an icon is drawn; a picture fills the space.
    public InvestmentPicture(Vector2 size, float icon)
    {
        CustomMinimumSize = size;
        _icon = icon;
        MouseFilter = MouseFilterEnum.Ignore;
    }

    // Godot makes an empty one of every node class now and then.
    public InvestmentPicture()
        : this(Vector2.Zero, 0f) { }

    public void Set(InvestmentLook? look, bool faint = false)
    {
        Modulate = new Color(1f, 1f, 1f, faint ? 0.55f : 1f);
        if (look == _look)
            return;
        _look = look;
        foreach (Node old in GetChildren())
        {
            RemoveChild(old);
            old.QueueFree();
        }
        if (look?.Model is { } model)
            AddChild(new PartPicture(model, look.Paint) { CustomMinimumSize = CustomMinimumSize });
        else if (look?.Icon is { } icon)
            AddChild(UiIcons.Make(icon, _icon, DesignTokens.TextHi));
    }
}
