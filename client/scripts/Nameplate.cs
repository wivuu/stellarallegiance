using Godot;
using StellarAllegiance.Ui;

// Shared pilot-name label shown floating above a ship. Billboarded + fixed on-screen size so it
// stays readable at any range/orientation, with no depth test so the hull never clips it, tinted by
// the pilot's team. RemoteShip shows one for every other player; PredictionController shows the
// local player's own name only while the F3 sector overview is open.
public static class Nameplate
{
    public static Label3D Create(byte team) =>
        new Label3D
        {
            Name = "Nameplate",
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            FixedSize = true, // constant on-screen size at any range
            NoDepthTest = true,
            FontSize = FontPx,
            OutlineSize = 8,
            Font = PlateFont(),
            Modulate = DesignTokens.FactionText(team), // tint by the pilot's team
            OutlineModulate = new Color(0f, 0f, 0f, 0.85f),
            Position = new Vector3(0f, 1.6f, 0f), // float just above the hull
            RenderPriority = 2,
        };

    private static Font PlateFont()
    {
        UiFonts.EnsureLoaded();
        return UiFonts.HudSemi;
    }

    // How tall the name is on screen, like the HUD's own text (HudDraw.SmallSize), and the size it is rendered at: larger,
    // so it stays sharp under a UI scale.
    private const float ScreenPx = HudDraw.SmallSize;
    private const int FontPx = 28;

    // Keep the name at that size under any camera FOV, window height and UI scale. A fixed-size Label3D is drawn as if one
    // unit away, where the view is 2·tan(fov/2) units high. Pass the F3 map's camera, or null for the flight view. It
    // only writes a real change, so it can run every frame.
    public static void UpdateScale(Label3D plate, Camera3D? mapCam)
    {
        Viewport view = plate.GetViewport();
        if ((mapCam ?? view.GetCamera3D()) is not { } cam)
            return;
        float height = Mathf.Max(1f, view.GetVisibleRect().Size.Y); // in UI pixels: the UI scale is in there already
        float ps = ScreenPx / FontPx * 2f * Mathf.Tan(Mathf.DegToRad(cam.Fov) * 0.5f) / height;
        if (!Mathf.IsEqualApprox(plate.PixelSize, ps))
            plate.PixelSize = ps;
    }

    // Shared create/update logic for a pilot nameplate — the null-coalesce, the unchanged-name
    // short-circuit, and the lazy Create+AddChild that PredictionController and RemoteShip both did
    // identically. Whether it shows is each one's own per-frame business (their _Process), so a new
    // plate starts hidden.
    public static void SetText(ref Label3D? nameplate, ref string pilotName, string? name, byte team, Node3D parent)
    {
        name ??= "";
        if (name == pilotName)
            return; // cheap: skip churn when the roster re-broadcasts unchanged
        pilotName = name;

        if (nameplate is null)
        {
            nameplate = Create(team);
            nameplate.Visible = false;
            parent.AddChild(nameplate);
        }
        nameplate.Text = name;
    }
}
