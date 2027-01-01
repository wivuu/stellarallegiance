using System.Collections.Generic;
using System.Linq;
using Godot;

namespace StellarAllegiance.Ui;

// ── THE KEY CARD ─────────────────────────────────────────────────────────────
// Our own keys on one screen (F1): the keyboard with what each key does, and beneath it the mouse and the gamepad. Drawn
// from the bindings, so it is right after a change too. Over the menus and over the flight; the ship flies on.
public sealed partial class KeyCard : SidePanel
{
    private const float Gap = 5f;
    private const float KeyHeight = 58f;

    private static readonly (InputBindings.Category Category, string Name)[] Groups =
    [
        (InputBindings.Category.Flight, "Fly"),
        (InputBindings.Category.Combat, "Fight"),
        (InputBindings.Category.Targeting, "Target"),
        (InputBindings.Category.View, "Look"),
        (InputBindings.Category.Team, "Team"),
        (InputBindings.Category.Screens, "Screens"),
    ];

    // Each row with the widths of its keys, 15 to a row. Key.None leaves a gap.
    private static readonly (Key Key, float Width)[][] Rows =
    [
        [
            (Key.Escape, 1f),
            (Key.None, 0.5f),
            (Key.F1, 1f),
            (Key.F2, 1f),
            (Key.F3, 1f),
            (Key.F4, 1f),
            (Key.None, 0.25f),
            (Key.F5, 1f),
            (Key.F6, 1f),
            (Key.F7, 1f),
            (Key.F8, 1f),
            (Key.None, 0.25f),
            (Key.F9, 1f),
            (Key.F10, 1f),
            (Key.F11, 1f),
            (Key.F12, 1f),
            (Key.Delete, 1f),
        ],
        [
            (Key.Quoteleft, 1f),
            (Key.Key1, 1f),
            (Key.Key2, 1f),
            (Key.Key3, 1f),
            (Key.Key4, 1f),
            (Key.Key5, 1f),
            (Key.Key6, 1f),
            (Key.Key7, 1f),
            (Key.Key8, 1f),
            (Key.Key9, 1f),
            (Key.Key0, 1f),
            (Key.Minus, 1f),
            (Key.Equal, 1f),
            (Key.Backspace, 2f),
        ],
        [
            (Key.Tab, 1.5f),
            (Key.Q, 1f),
            (Key.W, 1f),
            (Key.E, 1f),
            (Key.R, 1f),
            (Key.T, 1f),
            (Key.Y, 1f),
            (Key.U, 1f),
            (Key.I, 1f),
            (Key.O, 1f),
            (Key.P, 1f),
            (Key.Bracketleft, 1f),
            (Key.Bracketright, 1f),
            (Key.Backslash, 1.5f),
        ],
        [
            (Key.Capslock, 1.75f),
            (Key.A, 1f),
            (Key.S, 1f),
            (Key.D, 1f),
            (Key.F, 1f),
            (Key.G, 1f),
            (Key.H, 1f),
            (Key.J, 1f),
            (Key.K, 1f),
            (Key.L, 1f),
            (Key.Semicolon, 1f),
            (Key.Apostrophe, 1f),
            (Key.Enter, 2.25f),
        ],
        [
            (Key.Shift, 2.25f),
            (Key.Z, 1f),
            (Key.X, 1f),
            (Key.C, 1f),
            (Key.V, 1f),
            (Key.B, 1f),
            (Key.N, 1f),
            (Key.M, 1f),
            (Key.Comma, 1f),
            (Key.Period, 1f),
            (Key.Slash, 1f),
            (Key.None, 0.75f),
            (Key.Up, 1f),
            (Key.None, 1f),
        ],
        [
            (Key.Ctrl, 1.5f),
            (Key.Alt, 1.5f),
            (Key.Space, 6f),
            (Key.None, 3f),
            (Key.Left, 1f),
            (Key.Down, 1f),
            (Key.Right, 1f),
        ],
    ];

    private readonly Control _board = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly Dictionary<Key, (string Text, Color Mark)> _uses = [];

    protected override bool AtLeft => true;
    protected override float Wide => GetViewportRect().Size.X - 2f * Edge;
    protected override float Top => 40f;
    protected override float Bottom => 30f;
    protected override float Darkness => 0.98f;
    protected override string OwnKey => InputNames.ScreenKeys;

    // Above everything, menus too. Not while a key is being picked in the settings.
    public static void Toggle(Node context)
    {
        if (!SettingsDialog.Active)
            Toggle(ModalHost.Ensure(context), () => new KeyCard());
    }

    protected override void Build()
    {
        var head = AddHead("Your keys");
        foreach (var (category, name) in Groups)
        {
            head.AddChild(new Dot(Mark(category)));
            head.AddChild(UiKit.MakeLabel(name, UiKit.TextStyle.Label));
        }
        head.AddChild(UiKit.MakeButton("Change keys", () =>
            {
                Dismiss();
                SettingsDialog.Open(this, SettingsDialog.Page.Controls);
            }));

        foreach (var (key, _, brief) in InputBindings.Fixed)
            _uses[key] = (brief, DesignTokens.TextDim);
        var mouse = new List<(string Name, string Use)>();
        var pad = new List<(string Name, string Use)>();
        var chords = new List<(string Name, string Use)>();
        // With a list of its own for the combinations there is only room for the short names.
        bool tight = InputBindings.All.Sum(a => InputBindings.CurrentEvents(a.Id).Count(InputBindings.IsChord)) > 4;
        foreach (var action in InputBindings.All)
        foreach (InputEvent e in InputBindings.CurrentEvents(action.Id))
        {
            if (InputBindings.IsChord(e))
                chords.Add((InputBindings.Label(e) ?? "", tight ? action.Short : action.Display));
            else if (e is InputEventKey key && Rows.Any(r => r.Any(k => k.Key == key.PhysicalKeycode)))
                _uses[key.PhysicalKeycode] = (action.Short, Mark(action.Cat));
            else if (InputBindings.Label(e) is { } name)
            {
                if (e is InputEventJoypadButton or InputEventJoypadMotion)
                    pad.Add((name, tight ? action.Short : action.Display));
                else
                    mouse.Add((name, action.Display));
            }
        }
        mouse.Insert(0, ("Left mouse", "Fire guns"));
        mouse.Insert(0, ("Move", "Turn the ship"));

        _board.CustomMinimumSize = new Vector2(0, Rows.Length * (KeyHeight + Gap));
        _board.Draw += DrawBoard;
        _board.Resized += _board.QueueRedraw;
        Body.AddChild(_board);

        var lists = new HBoxContainer();
        lists.AddThemeConstantOverride("separation", 40);
        lists.AddChild(List("Mouse and other keys", mouse, 1));
        lists.AddChild(
            List(
                "On the command map",
                [
                    ("Click or drag", "Pick ships"),
                    ("Shift", "Pick more of them"),
                    ("Right click", "Order them, or fly there"),
                    ("Right drag, arrows", "Turn the map"),
                    ("Middle drag", "Move it"),
                    ("Wheel, + and −", "Zoom"),
                ],
                1
            )
        );
        if (tight)
            lists.AddChild(List("Two keys", chords, 2));
        else
            mouse.AddRange(chords);
        lists.AddChild(List("Gamepad", pad, tight ? 2 : 3));
        Body.AddChild(lists);
    }

    private static SectionPanel List(string title, List<(string Name, string Use)> uses, int columns)
    {
        var panel = new SectionPanel
        {
            Title = title,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = columns,
        };
        var grid = new GridContainer { Columns = columns * 2 };
        grid.AddThemeConstantOverride("h_separation", 14);
        grid.AddThemeConstantOverride("v_separation", 1);
        foreach (var (name, use) in uses)
        {
            grid.AddChild(UiKit.MakeLabel(name, UiKit.TextStyle.Label));
            var what = UiKit.MakeLabel(use, UiKit.TextStyle.Label, DesignTokens.TextHi);
            what.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            grid.AddChild(what);
        }
        panel.AddChild(grid);
        return panel;
    }

    private static Color Mark(InputBindings.Category category) =>
        category switch
        {
            InputBindings.Category.Flight => DesignTokens.TextHi,
            InputBindings.Category.Combat or InputBindings.Category.Inventory => DesignTokens.Danger,
            InputBindings.Category.Targeting => DesignTokens.Warn,
            InputBindings.Category.View => DesignTokens.GaugeShield,
            InputBindings.Category.Team => DesignTokens.Ok,
            _ => DesignTokens.TextDim,
        };

    private void DrawBoard()
    {
        float unit = (_board.Size.X + Gap) / 15f;
        for (int row = 0; row < Rows.Length; row++)
        {
            float x = 0f;
            foreach (var (key, width) in Rows[row])
            {
                if (key != Key.None)
                    DrawKey(new Rect2(x, row * (KeyHeight + Gap), width * unit - Gap, KeyHeight), key);
                x += width * unit;
            }
        }
    }

    private void DrawKey(Rect2 box, Key key)
    {
        bool used = _uses.TryGetValue(key, out var use);
        _board.DrawRect(box, new Color(DesignTokens.TextHi, used ? 0.07f : 0.025f));
        string name = InputBindings.Label(new InputEventKey { PhysicalKeycode = key }) ?? "";
        HudDraw.Text(
            _board,
            box.Position + new Vector2(9f, 22f),
            name,
            used ? DesignTokens.TextHi : DesignTokens.TextDim,
            DesignTokens.LabelSize
        );
        if (!used)
            return;
        HudDraw.Text(_board, box.Position + new Vector2(9f, 45f), use.Text, DesignTokens.Text2, DesignTokens.MicroSize);
        _board.DrawCircle(new Vector2(box.End.X - 12f, box.Position.Y + 14f), 3f, use.Mark, antialiased: true);
    }
}
