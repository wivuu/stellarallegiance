using Godot;

namespace StellarAllegiance.Ui;

// What a CREW GUNNER needs to know about the seat they are in, as plain text in the top right corner: whose ship it is,
// which turret they hold and what is mounted on it, and how to use it. Everything else in the flight HUD is the pilot's,
// pointed at the ridden hull and the seat's gun through HudSubject. Hidden while a full-screen surface (F3 map, hangar)
// owns the screen.
//
// Wired up by the Hud; the UiShowcase draws it from SetMock, so the gallery needs no live world.
public partial class GunnerStrip : Control
{
    private const float LineStep = HudLayout.TopTextHeight / 3f;

    // Where the lines end, for what else goes into that corner.
    public const float BottomEdge = HudLayout.Top + HudLayout.TopTextHeight;

    private WorldRenderer? _world;
    private GameNetClient? _net;
    private DefRegistry? _defs;

    private (string Ship, string Turret) _text;
    private bool _mock;

    public void Init(WorldRenderer world, GameNetClient net, DefRegistry defs)
    {
        _world = world;
        _net = net;
        _defs = defs;
        UiFonts.EnsureLoaded();
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        Visible = false;
    }

    // Fixed text without a world, net or defs (UiShowcase).
    public void SetMock(string captain, string hull, string turret, string gun)
    {
        UiFonts.EnsureLoaded();
        _mock = true;
        _text = Texts(captain, hull, turret, gun);
        CustomMinimumSize = new Vector2(0, BottomEdge);
    }

    private static (string, string) Texts(string captain, string hull, string turret, string gun) =>
        (
            hull.Length > 0 ? $"{captain}'s {hull}" : $"{captain}'s ship",
            gun.Length > 0 ? $"Turret {turret}, {gun}" : $"Turret {turret}"
        );

    public override void _Process(double delta)
    {
        if (_mock || _world == null || _net == null || _defs == null)
            return;
        Visible = _world.Ships.Riding && !SectorOverview.Active && !ShipLoadout.Active;
        if (!Visible || _world.Crew.SeatOf(_net.LocalClientId) is not { } seat)
            return; // riding without a seat can only be a one-frame race; keep what is there

        var text = Texts(
            NameOf(seat.CaptainId),
            _defs.TryGetShipDef(seat.ClassId, out var def) ? def.Name : "",
            CrewStore.SeatId(seat.SeatIndex),
            _defs.GetWeapon(seat.WeaponId)?.Name ?? ""
        );
        if (text == _text)
            return;
        _text = text;
        QueueRedraw();
    }

    public override void _Draw()
    {
        var end = new Vector2(Size.X - HudLayout.Side, HudLayout.Top + 12f);
        Line(_text.Ship, DesignTokens.TextHi, UiFonts.Semi);
        Line(_text.Turret, DesignTokens.TextHi, UiFonts.Regular);
        Line("Mouse to aim, left button to fire", DesignTokens.Text2, UiFonts.Regular);

        void Line(string text, Color color, Font font)
        {
            HudDraw.Text(this, end, text, color, align: HorizontalAlignment.Right, font: font);
            end.Y += LineStep;
        }
    }

    // Callsign for a client id from the lobby roster (snapshots carry no identity), or the raw id so it never reads blank.
    private string NameOf(int clientId)
    {
        foreach (var p in _net!.LobbyPlayers)
            if (p.Id == clientId && !string.IsNullOrEmpty(p.Name))
                return p.Name;
        return $"#{clientId}";
    }
}
