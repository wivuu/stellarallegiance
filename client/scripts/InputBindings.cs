using System;
using System.Collections.Generic;
using Godot;

// Client-only keybinding layer. Every rebindable flight/combat/view control is read through
// Godot's InputMap (Input.GetAxis / Input.IsActionPressed / InputEvent.IsActionPressed) instead
// of hardcoded Key.X polls, so players can remap them (and use a gamepad) from Settings → Controls.
//
// Defaults come from the chosen layout (KeyLayouts) and are registered into the InputMap at runtime — no
// fragile project.godot literals. The player's changes persist in UserPrefs, apart for each layout, as compact
// event strings and are re-applied on top of it at boot (Apply). Bindings are purely a local input concern (no wire/sim/server involvement), so the
// headless AutoInput() path, determinism, and the dotnet suites are untouched.
public static class InputBindings
{
    public enum Category
    {
        Flight,
        Combat,
        Inventory,
        Targeting,
        View,
        Team,
        Screens,
    }

    // `Short` is what fits on a key of the key card.
    public sealed record Action(string Id, string Display, Category Cat, string Short);

    // The rebindable catalog in UI display order. Paired flight axes are listed so the two halves
    // sit together; ShipController reads each pair via Input.GetAxis(negative, positive) preserving
    // the old ShipController.Axis(pos, neg) sign conventions (see ReadInput).
    public static readonly Action[] All =
    {
        new("thrust_forward", "Full throttle (hold)", Category.Flight, "Throttle"),
        new("thrust_back", "Reverse (hold)", Category.Flight, "Reverse"),
        new("throttle_up", "Held throttle up 10%", Category.Flight, "Hold +"),
        new("throttle_down", "Held throttle down 10%", Category.Flight, "Hold -"),
        new("throttle_zero", "Held throttle off", Category.Flight, "Hold off"),
        new("throttle_third", "Held throttle 1/3", Category.Flight, "Hold 1/3"),
        new("throttle_two_thirds", "Held throttle 2/3", Category.Flight, "Hold 2/3"),
        new("throttle_full", "Held throttle full", Category.Flight, "Hold full"),
        new("match_speed", "Match the target's speed", Category.Flight, "Match"),
        new("vector_lock", "Vector lock (coast)", Category.Flight, "Coast"),
        new("strafe_left", "Strafe left", Category.Flight, "Left"),
        new("strafe_right", "Strafe right", Category.Flight, "Right"),
        new("strafe_up", "Strafe up", Category.Flight, "Up"),
        new("strafe_down", "Strafe down", Category.Flight, "Down"),
        new("yaw_left", "Yaw left", Category.Flight, "Yaw"),
        new("yaw_right", "Yaw right", Category.Flight, "Yaw"),
        new("pitch_up", "Pitch up", Category.Flight, "Pitch"),
        new("pitch_down", "Pitch down", Category.Flight, "Pitch"),
        new("roll_left", "Roll left", Category.Flight, "Roll"),
        new("roll_right", "Roll right", Category.Flight, "Roll"),
        new("roll_modifier", "Turning rolls (hold)", Category.Flight, "Roll"),
        new("fire_primary", "Fire guns", Category.Combat, "Fire"),
        new("fire_secondary", "Fire missile", Category.Combat, "Missile"),
        new("afterburner", "Afterburner", Category.Combat, "Boost"),
        new("drop_chaff", "Drop chaff", Category.Combat, "Chaff"),
        new("drop_mine", "Drop mine", Category.Combat, "Mine"),
        new("drop_probe", "Drop probe", Category.Combat, "Probe"),
        new("toggle_cloak", "Cloak", Category.Combat, "Cloak"),
        new("toggle_shield", "Carrier shield", Category.Combat, "Shield"),
        new("engage_autopilot", "Autopilot", Category.Combat, "Autopilot"),
        new("ripcord", "Ripcord, or cancel it", Category.Combat, "Ripcord"),
        // InventoryPanel. They work with it closed too.
        new("reload", "Reload from the hold", Category.Inventory, "Reload"),
        new("hold_next", "Next item in the hold", Category.Inventory, "Next item"),
        new("hold_drop", "Drop the picked item", Category.Inventory, "Drop item"),
        new("gun_1", "Gun 1 on or off", Category.Inventory, "Gun 1"),
        new("gun_2", "Gun 2 on or off", Category.Inventory, "Gun 2"),
        new("gun_3", "Gun 3 on or off", Category.Inventory, "Gun 3"),
        new("gun_4", "Gun 4 on or off", Category.Inventory, "Gun 4"),
        new("guns_all", "All guns on", Category.Inventory, "All guns"),
        new("swap_gun_1", "Swap gun 1", Category.Inventory, "Swap gun 1"),
        new("swap_gun_2", "Swap gun 2", Category.Inventory, "Swap gun 2"),
        new("swap_gun_3", "Swap gun 3", Category.Inventory, "Swap gun 3"),
        new("swap_gun_4", "Swap gun 4", Category.Inventory, "Swap gun 4"),
        new("swap_missile", "Swap missiles", Category.Inventory, "Swap missiles"),
        new("swap_chaff", "Swap chaff", Category.Inventory, "Swap chaff"),
        new("swap_shield", "Swap shield", Category.Inventory, "Swap shield"),
        new("swap_cloak", "Swap cloak", Category.Inventory, "Swap cloak"),
        new("swap_booster", "Swap booster", Category.Inventory, "Swap booster"),
        new("swap_mine", "Swap mines", Category.Inventory, "Swap mines"),
        new("swap_probe", "Swap probes", Category.Inventory, "Swap probes"),
        new("load_ammo", "Load an ammo pack", Category.Inventory, "Load ammo"),
        new("load_fuel", "Load a fuel pod", Category.Inventory, "Load fuel"),
        // A family's key steps to its next ship or base; the two held keys change what the step is (TargetMarkers).
        new("cycle_target", "Next target", Category.Targeting, "Next"),
        new("target_nearest", "Nearest instead (hold)", Category.Targeting, "Nearest"),
        new("target_previous", "Previous instead (hold)", Category.Targeting, "Previous"),
        new("target_enemy", "Enemy ship", Category.Targeting, "Enemy"),
        new("target_enemy_fighter", "Enemy fighter", Category.Targeting, "Fighter"),
        new("target_enemy_bomber", "Enemy bomber", Category.Targeting, "Bomber"),
        new("target_enemy_miner", "Enemy miner", Category.Targeting, "Miner"),
        new("target_enemy_constructor", "Enemy constructor", Category.Targeting, "Constr."),
        new("target_enemy_base", "Enemy base", Category.Targeting, "Base"),
        new("target_friendly", "Friendly ship", Category.Targeting, "Friend"),
        new("target_friendly_fighter", "Friendly fighter", Category.Targeting, "Friend"),
        new("target_friendly_bomber", "Friendly bomber", Category.Targeting, "Our bomber"),
        new("target_friendly_miner", "Friendly miner", Category.Targeting, "Our miner"),
        new("target_friendly_constructor", "Friendly constructor", Category.Targeting, "Our constr."),
        new("target_friendly_pod", "Friendly escape pod", Category.Targeting, "Our pod"),
        new("target_friendly_base", "Friendly base", Category.Targeting, "Our base"),
        new("target_attacker", "Who is hurting me most", Category.Targeting, "Attacker"),
        new("target_reticle", "Under my crosshair", Category.Targeting, "Aimed at"),
        new("target_order", "Target of my order, or of the last call", Category.Targeting, "Ordered"),
        new("target_clear", "Clear target", Category.Targeting, "Clear"),
        new("cycle_labels", "Labels: all, normal, target, none", Category.Targeting, "Labels"),
        new("toggle_view", "Cockpit or outside", Category.View, "View"),
        new("toggle_mouse", "Mouse steers, or is free", Category.View, "Mouse"),
        new("look_left", "Look left (hold)", Category.View, "Look left"),
        new("look_right", "Look right (hold)", Category.View, "Look right"),
        new("look_back", "Look back (hold)", Category.View, "Look back"),
        new("view_target", "Target camera", Category.View, "Target cam"),
        new("view_missile", "Missile camera", Category.View, "Missile cam"),
        new("view_flyby", "Flyby camera", Category.View, "Flyby"),
        new("view_orbit", "Orbit camera", Category.View, "Orbit"),
        new("view_track", "Tracking camera", Category.View, "Tracking"),
        new("scope_zoom_in", "Scope, zoom in", Category.View, "Zoom in"),
        new("scope_zoom_out", "Scope, zoom out", Category.View, "Zoom out"),
        new("quick_chat", "Quick chat menu", Category.Team, "Quick chat"),
        new("chat_up", "Older chat", Category.Team, "Older chat"),
        new("chat_down", "Newer chat", Category.Team, "Newer chat"),
        new("accept_order", "Accept an order", Category.Team, "Accept"),
        new("drop_order", "Decline an order, or drop it", Category.Team, "Decline"),
        new("vote_yes", "Vote yes", Category.Team, "Vote yes"),
        new("vote_no", "Vote no", Category.Team, "Vote no"),
        new("screen_keys", "Key card", Category.Screens, "Keys"),
        new("screen_map", "Map", Category.Screens, "Map"),
        new("screen_hangar", "Hangar", Category.Screens, "Hangar"),
        new("screen_investment", "Investment", Category.Screens, "Investment"),
        new("screen_team", "Pilots and scores", Category.Screens, "Pilots"),
        new("screen_game", "State of the game", Category.Screens, "Game"),
        new("screen_inventory", "Inventory in flight", Category.Screens, "Inventory"),
    };

    // What can't be changed: the keys of the menus. (Nor can the left mouse button in flight, which fires.)
    public static readonly (Key Key, string Display, string Short)[] Fixed =
    [
        (Key.Escape, "Free the mouse, then the menu", "Menu"),
        (Key.Enter, "Talk", "Talk"),
    ];

    // ---- Keys that don't count right now --------------------------------------

    private const KeyModifierMask Modifiers = KeyModifierMask.MaskCtrl | KeyModifierMask.MaskShift | KeyModifierMask.MaskAlt;

    // Everything each action is bound to. Of it the InputMap gets what counts at the moment: nothing on a lent key, and
    // no R while Ctrl is down and Ctrl+R does something else (Godot would do both).
    private static readonly Dictionary<string, List<InputEvent>> Bound = [];
    private static readonly HashSet<(Key Key, KeyModifierMask With)> Chords = [];
    private static IReadOnlySet<Key> _lent = new HashSet<Key>();
    private static KeyModifierMask _held;

    // Take these keys away from whatever they do, until TakeBack. The bindings shown and saved don't change.
    public static void Lend(IReadOnlySet<Key> keys)
    {
        EnsureInit();
        _lent = keys;
        Refresh();
    }

    public static void TakeBack() => Lend(new HashSet<Key>());

    // Which of Ctrl, Shift and Alt are down now (ModifierKeys).
    public static void Hold(KeyModifierMask held)
    {
        if (held == _held)
            return;
        _held = held;
        Refresh();
    }

    private static void Refresh()
    {
        Chords.Clear();
        foreach (var events in Bound.Values)
        foreach (var e in events)
            if (e is InputEventKey key && With(key) != 0)
                Chords.Add((key.PhysicalKeycode, With(key)));
        foreach (var (action, events) in Bound)
        {
            var now = events.FindAll(Counts);
            var then = InputMap.ActionGetEvents(action);
            if (now.Count == then.Count && now.TrueForAll(then.Contains))
                continue; // untouched, or a key held down for it would be let go
            if (Input.IsActionPressed(action))
                Input.ActionRelease(action); // its key going up won't be seen
            InputMap.ActionEraseEvents(action);
            foreach (InputEvent e in now)
                InputMap.ActionAddEvent(action, e);
        }

        static bool Counts(InputEvent e)
        {
            if (e is not InputEventKey key)
                return true;
            if (_lent.Contains(key.PhysicalKeycode))
                return false;
            var own = With(key);
            foreach (var (other, with) in Chords)
                if (other == key.PhysicalKeycode && with != own && (with & own) == own && (with & _held) == with)
                    return false;
            return true;
        }
    }

    private static KeyModifierMask With(InputEventKey key) => key.GetModifiersMask() & Modifiers;

    public static InputEventKey KeyWith(KeyModifierMask with, Key key) =>
        new()
        {
            PhysicalKeycode = key,
            CtrlPressed = (with & KeyModifierMask.MaskCtrl) != 0,
            ShiftPressed = (with & KeyModifierMask.MaskShift) != 0,
            AltPressed = (with & KeyModifierMask.MaskAlt) != 0,
        };

    public static bool IsChord(InputEvent e) => e is InputEventKey key && With(key) != 0;

    private static Dictionary<string, List<InputEvent>>? _defaults;
    private static bool _initialized;

    // ---- Boot / lazy init ----------------------------------------------------

    // Register the actions + apply persisted overrides. Called at boot (SfxManager._Ready) before
    // any frame reads input; also self-heals via EnsureInit so the settings dialog works in the
    // --ui-showcase boot where SfxManager isn't in the scene.
    public static void Apply(Node parent)
    {
        EnsureInit();
        parent.AddChild(new ModifierKeys { Name = "ModifierKeys" });
    }

    private static void EnsureInit()
    {
        if (_initialized)
            return;
        _initialized = true;
        UserPrefs.SettleKeyLayout();
        Load();
    }

    // Registers the chosen layout with the player's changes to it.
    private static void Load()
    {
        var layout = UserPrefs.KeyLayout;
        _defaults = KeyLayouts.Build(layout);
        // A key the player bound themselves is theirs: a default (one of a later version, say) gives way to it.
        var taken = new HashSet<string>();
        foreach (Action a in All)
            if (UserPrefs.Binding(layout, a.Id) is { } own)
                taken.UnionWith(own);
        foreach (Action a in All)
            SetEvents(a.Id, LoadOrDefault(a.Id));
        Refresh();

        List<InputEvent> LoadOrDefault(string action)
        {
            if (UserPrefs.Binding(layout, action) is { } own)
                return DecodeEvents(own);
            var events = CloneDefaults(action);
            events.RemoveAll(e => Encode(e) is { } key && taken.Contains(key));
            return events;
        }
    }

    public static void UseLayout(KeyLayout layout)
    {
        EnsureInit();
        UserPrefs.SetKeyLayout(layout);
        Load();
    }

    // ---- Query / describe ----------------------------------------------------

    // Current events bound to an action, as a fresh mutable list.
    public static List<InputEvent> CurrentEvents(string action)
    {
        EnsureInit();
        return Bound.TryGetValue(action, out var events) ? [.. events] : [];
    }

    // Short human label for the UI, e.g. "W", "Space", "Left mouse", "Pad A".
    public static string Describe(string action)
    {
        var parts = Labels(action);
        return parts.Count > 0 ? string.Join(", ", parts) : "Not set";
    }

    // The same, one by one.
    public static List<string> Labels(string action)
    {
        var parts = new List<string>();
        foreach (InputEvent e in CurrentEvents(action))
            if (Label(e) is { } s)
                parts.Add(s);
        return parts;
    }

    // The one to show on a button; "" when the action has no key.
    public static string KeyOf(string action)
    {
        EnsureInit();
        if (!KeyNames.TryGetValue(action, out string? name))
            KeyNames[action] = name = Labels(action) is [var first, ..] ? first : "";
        return name;
    }

    private static readonly Dictionary<string, string> KeyNames = []; // the HUD asks with every redraw

    // ---- Rebind / reset ------------------------------------------------------

    // Bind ev to action, replacing the existing same-device (keyboard/mouse OR gamepad) event so a
    // key rebind keeps the gamepad binding and vice-versa. Any other action already holding the
    // exact same event is cleared (returned so the UI can refresh it). Persists both sides.
    public static string? Rebind(string action, InputEvent ev)
    {
        EnsureInit();
        string enc = Encode(ev)!;
        string cls = DeviceClass(ev);

        string? conflict = null;
        foreach (Action a in All)
        {
            if (a.Id == action)
                continue;
            var evs = CurrentEvents(a.Id);
            if (evs.RemoveAll(e => Encode(e) == enc) > 0)
            {
                SetEvents(a.Id, evs);
                Persist(a.Id, evs);
                conflict = a.Id;
            }
        }

        var cur = CurrentEvents(action);
        cur.RemoveAll(e => DeviceClass(e) == cls);
        cur.Add(ev);
        SetEvents(action, cur);
        Refresh();
        Persist(action, cur);
        return conflict;
    }

    // The keys of the chosen layout as it comes, without the player's changes to it.
    public static void ResetAll()
    {
        EnsureInit();
        foreach (Action a in All)
            UserPrefs.SetBinding(UserPrefs.KeyLayout, a.Id, null);
        Load();
    }

    // The gamepad dead zone setting changed: every action carries its own copy.
    public static void ApplyDeadzone()
    {
        EnsureInit();
        foreach (Action a in All)
            InputMap.ActionSetDeadzone(a.Id, UserPrefs.PadDeadzone);
    }

    // ---- Snapshot / revert (for the settings dialog CANCEL) ------------------

    // The layout, and the changes to each of them.
    public sealed record Saved(KeyLayout Layout, Dictionary<(KeyLayout Layout, string Action), string[]> Changes);

    public static Saved Snapshot()
    {
        EnsureInit();
        var changes = new Dictionary<(KeyLayout, string), string[]>();
        foreach (var layout in Enum.GetValues<KeyLayout>())
        foreach (Action a in All)
            if (UserPrefs.Binding(layout, a.Id) is { } own)
                changes[(layout, a.Id)] = own;
        return new Saved(UserPrefs.KeyLayout, changes);
    }

    public static void Restore(Saved saved)
    {
        foreach (var layout in Enum.GetValues<KeyLayout>())
        foreach (Action a in All)
            UserPrefs.SetBinding(layout, a.Id, saved.Changes.GetValueOrDefault((layout, a.Id)));
        UseLayout(saved.Layout);
    }

    // Turn a raw captured event into the canonical event to bind, or null if it isn't a valid
    // single binding (release/echo, mouse motion, wheel, tiny stick deflection). Used by the
    // settings dialog's capture mode.
    public static InputEvent? NormalizeCaptured(InputEvent e)
    {
        switch (e)
        {
            case InputEventKey { Echo: false } k:
                Key pk = k.PhysicalKeycode != Key.None ? k.PhysicalKeycode : k.Keycode;
                // Ctrl, Shift and Alt may be the start of a combination: alone they count when they go up.
                bool modifier = pk is Key.Ctrl or Key.Shift or Key.Alt;
                return pk == Key.None || k.Pressed == modifier ? null : KeyWith(modifier ? 0 : With(k), pk);
            case InputEventMouseButton { Pressed: true } m
                when m.ButtonIndex
                    is not (MouseButton.WheelUp or MouseButton.WheelDown or MouseButton.WheelLeft or MouseButton.WheelRight):
                return new InputEventMouseButton { ButtonIndex = m.ButtonIndex };
            case InputEventJoypadButton { Pressed: true } jb:
                return new InputEventJoypadButton { ButtonIndex = jb.ButtonIndex };
            case InputEventJoypadMotion jm when Mathf.Abs(jm.AxisValue) > 0.6f:
                return new InputEventJoypadMotion { Axis = jm.Axis, AxisValue = jm.AxisValue < 0 ? -1f : 1f };
            default:
                return null;
        }
    }

    // ---- Internals -----------------------------------------------------------

    private static void SetEvents(string action, List<InputEvent> events)
    {
        KeyNames.Remove(action);
        if (!InputMap.HasAction(action))
            InputMap.AddAction(action, UserPrefs.PadDeadzone); // keys and buttons ignore it
        Bound[action] = events;
    }

    // Persist an action's events as a change to the chosen layout, or drop the row when they are the layout's own.
    private static void Persist(string action, List<InputEvent> events)
    {
        string[] enc = EncodeEvents(events);
        string[] def = EncodeEvents(CloneDefaults(action));
        UserPrefs.SetBinding(UserPrefs.KeyLayout, action, SequenceEqual(enc, def) ? null : enc);
    }

    private static List<InputEvent> CloneDefaults(string action)
    {
        var list = new List<InputEvent>();
        if (_defaults != null && _defaults.TryGetValue(action, out var evs))
            list.AddRange(evs);
        return list;
    }

    private static string DeviceClass(InputEvent e) => e is InputEventJoypadButton or InputEventJoypadMotion ? "pad" : "kbm";

    private static bool SequenceEqual(string[] a, string[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i])
                return false;
        return true;
    }

    // ---- Encode / decode (compact strings for ConfigFile) --------------------

    private static string[] EncodeEvents(List<InputEvent> events)
    {
        var res = new List<string>();
        foreach (InputEvent e in events)
        {
            string? s = Encode(e);
            if (s != null)
                res.Add(s);
        }
        return res.ToArray();
    }

    private static List<InputEvent> DecodeEvents(string[] encoded)
    {
        var res = new List<InputEvent>();
        foreach (string s in encoded)
        {
            InputEvent? e = Decode(s);
            if (e != null)
                res.Add(e);
        }
        return res;
    }

    private static string? Encode(InputEvent e) =>
        e switch
        {
            InputEventKey k when With(k) != 0 => $"k:{(int)k.PhysicalKeycode}:{(long)With(k)}",
            InputEventKey k => $"k:{(int)(k.PhysicalKeycode != Key.None ? k.PhysicalKeycode : k.Keycode)}",
            InputEventMouseButton m => $"m:{(int)m.ButtonIndex}",
            InputEventJoypadButton jb => $"jb:{(int)jb.ButtonIndex}",
            InputEventJoypadMotion jm => $"ja:{(int)jm.Axis}:{(jm.AxisValue < 0 ? -1 : 1)}",
            _ => null,
        };

    private static InputEvent? Decode(string s)
    {
        string[] p = s.Split(':');
        switch (p[0])
        {
            case "k":
                return KeyWith(p.Length > 2 ? (KeyModifierMask)long.Parse(p[2]) : 0, (Key)int.Parse(p[1]));
            case "m":
                return new InputEventMouseButton { ButtonIndex = (MouseButton)int.Parse(p[1]) };
            case "jb":
                return new InputEventJoypadButton { ButtonIndex = (JoyButton)int.Parse(p[1]) };
            case "ja":
                return new InputEventJoypadMotion { Axis = (JoyAxis)int.Parse(p[1]), AxisValue = int.Parse(p[2]) };
            default:
                return null;
        }
    }

    public static string? Label(InputEvent e)
    {
        switch (e)
        {
            case InputEventKey k:
                Key pk = k.PhysicalKeycode != Key.None ? k.PhysicalKeycode : k.Keycode;
                string s = pk switch
                {
                    Key.Bracketleft => "[",
                    Key.Bracketright => "]",
                    Key.Semicolon => ";",
                    Key.Apostrophe => "'",
                    Key.Backslash => "\\",
                    Key.Minus => "-",
                    Key.Equal => "=",
                    Key.Comma => ",",
                    Key.Period => ".",
                    Key.Slash => "/",
                    Key.Quoteleft => "`",
                    Key.Pageup => "Page Up",
                    Key.Pagedown => "Page Down",
                    _ => OS.GetKeycodeString(pk),
                };
                if (string.IsNullOrEmpty(s))
                    return null;
                foreach (
                    var (mask, key) in new[]
                    {
                        (KeyModifierMask.MaskAlt, Key.Alt),
                        (KeyModifierMask.MaskShift, Key.Shift),
                        (KeyModifierMask.MaskCtrl, Key.Ctrl),
                    }
                )
                    if ((With(k) & mask) != 0)
                        s = $"{OS.GetKeycodeString(key)}+{s}";
                return s;
            case InputEventMouseButton m:
                return m.ButtonIndex switch
                {
                    MouseButton.Left => "Left mouse",
                    MouseButton.Right => "Right mouse",
                    MouseButton.Middle => "Middle mouse",
                    MouseButton.WheelUp => "Wheel up",
                    MouseButton.WheelDown => "Wheel down",
                    _ => $"Mouse {(int)m.ButtonIndex}",
                };
            case InputEventJoypadButton jb:
                return PadName(jb.ButtonIndex.ToString());
            case InputEventJoypadMotion jm:
                return PadName(jm.Axis.ToString(), jm.AxisValue < 0);
            default:
                return null;
        }
    }

    // Godot's names read back to front: "TriggerRight" is the right trigger, "LeftX" the left stick, sideways.
    private static string PadName(string name, bool negative = false) =>
        name switch
        {
            "A" or "B" or "X" or "Y" => $"Pad {name}",
            "TriggerLeft" => "Left trigger",
            "TriggerRight" => "Right trigger",
            "LeftShoulder" => "Left bumper",
            "RightShoulder" => "Right bumper",
            "LeftStick" => "Left stick press",
            "RightStick" => "Right stick press",
            "LeftX" => negative ? "Left stick left" : "Left stick right",
            "LeftY" => negative ? "Left stick up" : "Left stick down",
            "RightX" => negative ? "Right stick left" : "Right stick right",
            "RightY" => negative ? "Right stick up" : "Right stick down",
            "DpadUp" => "D-pad up",
            "DpadDown" => "D-pad down",
            "DpadLeft" => "D-pad left",
            "DpadRight" => "D-pad right",
            _ => $"Pad {name}",
        };
}
