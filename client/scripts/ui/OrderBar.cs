using System;
using Godot;

namespace StellarAllegiance.Ui;

// ── THE ORDER BAR ────────────────────────────────────────────────────────────
// At the bottom of the command map: who gets the next order and what a right-click where the mouse is would tell them.
// Beneath it who to pick, for when they are hard to click out there.
public sealed partial class OrderBar : VBoxContainer
{
    public enum Pick
    {
        Me,
        Sector,
        Team,
        Nobody,
    }

    private const double SentSeconds = 2.5;

    private readonly Label _who = UiKit.MakeLabel("", UiKit.TextStyle.Name);
    private readonly Label _what = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
    private readonly FlatButton _me,
        _sector,
        _team,
        _release,
        _nobody;
    private double _sent; // seconds the last order still stands there

    public event Action<Pick>? Picked;
    public event Action? Released; // they are to do as they like again

    public OrderBar()
    {
        MouseFilter = MouseFilterEnum.Stop;
        AddThemeConstantOverride("separation", 4);

        var line = new HBoxContainer { Alignment = AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
        line.AddThemeConstantOverride("separation", 12);
        foreach (var label in new[] { _who, _what })
        {
            label.AddThemeColorOverride("font_outline_color", new Color(DesignTokens.Void, 0.6f));
            label.AddThemeConstantOverride("outline_size", HudDraw.EdgeSize);
            line.AddChild(label);
        }
        AddChild(line);

        var row = new HBoxContainer { Alignment = AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 4);
        AddChild(row);
        row.AddChild(UiKit.MakeLabel("Pick", UiKit.TextStyle.Label));
        _me = Button("yourself", () => Picked?.Invoke(Pick.Me));
        _sector = Button("", () => Picked?.Invoke(Pick.Sector));
        _team = Button("", () => Picked?.Invoke(Pick.Team));
        _nobody = Button("nobody", () => Picked?.Invoke(Pick.Nobody), ButtonVariant.Ghost);
        _release = Button("Cancel their orders", () => Released?.Invoke(), ButtonVariant.Ghost);

        var keys = UiKit.MakeLabel(
            "Drag to pick several, hold Shift to add. Right-drag turns the map, middle-drag moves it, the wheel zooms.",
            UiKit.TextStyle.Micro
        );
        keys.HorizontalAlignment = HorizontalAlignment.Center;
        AddChild(keys);

        FlatButton Button(string text, Action does, ButtonVariant variant = ButtonVariant.Secondary)
        {
            var button = UiKit.MakeButton(text, does, variant);
            button.TextSize = DesignTokens.LabelSize;
            button.FocusMode = FocusModeEnum.None; // Enter opens the chat here
            row.AddChild(button);
            return button;
        }
    }

    // A click there is not for the map behind it.
    public bool Covers(Vector2 point) => IsVisibleInTree() && GetGlobalRect().HasPoint(point);

    // Who is around to be picked, and whether anybody is.
    public void SetShips(bool flying, int inSector, int inTeam, bool picked, bool ordered)
    {
        _me.Visible = flying;
        _sector.Text = $"this sector ({inSector})";
        _sector.Disabled = inSector == 0;
        _team.Text = $"the whole team ({inTeam})";
        _team.Disabled = inTeam == 0;
        _release.Visible = ordered;
        _nobody.Visible = picked;
    }

    public void SetOrder(string who, string what, bool refused)
    {
        if (_sent > 0)
            return;
        _who.Text = who;
        _who.Visible = who.Length > 0;
        _what.Text = what;
        _what.AddThemeColorOverride("font_color", refused ? DesignTokens.Warn : DesignTokens.Text2);
    }

    // The order just given stands there for a moment.
    public void ShowSent(string who, string what)
    {
        _sent = 0;
        SetOrder(who, what, refused: false);
        _what.AddThemeColorOverride("font_color", DesignTokens.Ok);
        _sent = SentSeconds;
    }

    public override void _Process(double delta) => _sent -= delta;
}
