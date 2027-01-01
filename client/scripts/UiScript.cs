using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;

// `--ui-do="<step>; <step>; …"` (after `--`) uses the game through real input events, for checking a screen by
// working it instead of only looking at it. Works headless too, without the shots. The steps:
//   wait <seconds>        press <text>[#n]   the nth visible button (or row) that says so, from the top left
//   click <x> <y>         rclick <x> <y>     hover <x> <y>      in canvas pixels
//   scroll <notches>      the wheel, down for more than 0, where the mouse was last
//   key <name>            type <text>        a Godot key name, like Enter, Escape, F5, Q, Ctrl+1; text goes to the focused field
//   button <name>         a mouse button in flight: Right, Middle
//   shot <path>           print <text>       a picture; a line on stdout
//   quit
// A step that can't be done says "UI_DO_FAILED" on stdout and the script goes on.
public sealed partial class UiScript : Node
{
    private const string Flag = "--ui-do=";

    private readonly Queue<string> _steps = new();
    private double _wait = 1; // the first screen has to come up
    private Vector2 _mouse;
    private MouseButton _button;
    private Key _with; // Ctrl, Shift or Alt, held with it
    private Key _held; // until the next step, as some keys are read by polling

    public static void StartIfRequested(Node parent)
    {
        if (OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith(Flag)) is not { } arg)
            return;
        var script = new UiScript { Name = "UiScript", ProcessMode = ProcessModeEnum.Always };
        foreach (
            string step in arg[Flag.Length..]
                .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        )
            script._steps.Enqueue(step);
        if (Headless)
            parent.GetTree().Root.Size = new Vector2I(1600, 900); // or every screen is laid out in no room at all
        parent.AddChild(script);
    }

    private static bool Headless => DisplayServer.GetName() == "headless";

    public override void _Process(double delta)
    {
        _wait -= delta;
        if (_wait > 0 || !_steps.TryDequeue(out string? step))
            return;
        if (_held != Key.None)
            Input.ParseInputEvent(KeyEvent(_held, 0, false));
        if (_with != Key.None)
            Input.ParseInputEvent(KeyEvent(_with, 0, false));
        _held = _with = Key.None;
        if (_button != MouseButton.None)
            Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = _button, Pressed = false });
        _button = MouseButton.None;
        _wait = 0.15; // a few frames for the screen to answer
        int space = step.IndexOf(' ');
        string verb = space < 0 ? step : step[..space],
            rest = space < 0 ? "" : step[(space + 1)..].Trim();
        if (!Do(verb, rest))
            GD.Print("UI_DO_FAILED:" + step);
    }

    private bool Do(string verb, string rest)
    {
        switch (verb)
        {
            case "wait":
                _wait = double.Parse(rest, CultureInfo.InvariantCulture);
                return true;
            case "press":
                string[] parts = rest.Split('#');
                int nth = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 1;
                if (Saying(parts[0]).Skip(nth - 1).FirstOrDefault() is not { } control)
                    return false;
                Click(control.GetGlobalRect().GetCenter());
                return true;
            case "click":
                Click(Point(rest));
                return true;
            case "rclick":
                Click(Point(rest), MouseButton.Right);
                return true;
            case "button": // in flight: held until the next step, as it is read by polling
                _button = Enum.Parse<MouseButton>(rest);
                Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = _button, Pressed = true });
                return true;
            case "hover":
                Move(Point(rest));
                return true;
            case "scroll":
                int notches = int.Parse(rest, CultureInfo.InvariantCulture);
                for (int i = 0; i < Math.Abs(notches); i++)
                    Click(_mouse, notches > 0 ? MouseButton.WheelDown : MouseButton.WheelUp);
                return true;
            case "key":
                string[] keys = rest.Split('+');
                var key = OS.FindKeycodeFromString(keys[^1]);
                if (key == Key.None)
                    return false;
                _held = key;
                _with = keys.Length > 1 ? OS.FindKeycodeFromString(keys[0]) : Key.None;
                if (_with != Key.None)
                    Input.ParseInputEvent(KeyEvent(_with, 0, true));
                var down = KeyEvent(key, 0, true);
                (down.CtrlPressed, down.ShiftPressed, down.AltPressed) = (
                    _with == Key.Ctrl,
                    _with == Key.Shift,
                    _with == Key.Alt
                );
                Input.ParseInputEvent(down);
                return true;
            case "type":
                foreach (var rune in rest.EnumerateRunes())
                    Press(Key.None, rune.Value);
                return true;
            case "shot":
                if (Headless)
                    return false;
                GetViewport().GetTexture().GetImage().SavePng(rest);
                GD.Print("UI_SHOT_SAVED:" + rest);
                return true;
            case "print":
                GD.Print(rest);
                return true;
            case "quit":
                GetTree().Quit();
                return true;
        }
        return false;
    }

    private static Vector2 Point(string text)
    {
        float[] xy =
        [
            .. text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(n => float.Parse(n, CultureInfo.InvariantCulture)),
        ];
        return new Vector2(xy[0], xy[1]);
    }

    // Buttons with that text, and other things to click that hold a label with it.
    private IEnumerable<Control> Saying(string text)
    {
        return GetTree()
            .Root.FindChildren("*", "Control", recursive: true, owned: false)
            .OfType<Control>()
            .Where(c => c.IsVisibleInTree() && Says(c))
            .OrderBy(c => c.GetGlobalRect().Position.Y)
            .ThenBy(c => c.GetGlobalRect().Position.X);

        bool Says(Control c) =>
            c is Button b ? b.Text == text : c is Label l && l.Text == text && l.GetParent() is not Button;
    }

    private void Move(Vector2 at)
    {
        _mouse = at;
        Push(new InputEventMouseMotion { Position = at, GlobalPosition = at });
    }

    private void Click(Vector2 at, MouseButton button = MouseButton.Left)
    {
        Move(at);
        foreach (bool down in new[] { true, false })
            Push(
                new InputEventMouseButton
                {
                    Position = at,
                    GlobalPosition = at,
                    ButtonIndex = button,
                    ButtonMask = down && button == MouseButton.Left ? MouseButtonMask.Left : 0,
                    Pressed = down,
                }
            );
    }

    private void Press(Key key, long unicode)
    {
        foreach (bool down in new[] { true, false })
            Push(KeyEvent(key, unicode, down));
    }

    private static InputEventKey KeyEvent(Key key, long unicode, bool down) =>
        new()
        {
            Keycode = key,
            PhysicalKeycode = key,
            Unicode = unicode,
            Pressed = down,
        };

    // Canvas coordinates, so not through Input.ParseInputEvent, which takes window pixels.
    private void Push(InputEvent input) => GetTree().Root.PushInput(input, inLocalCoords: true);
}
