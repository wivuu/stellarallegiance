using System;
using System.Collections.Generic;
using Godot;

// Client-only keybinding layer. Every rebindable flight/combat/view control is read through
// Godot's InputMap (Input.GetAxis / Input.IsActionPressed / InputEvent.IsActionPressed) instead
// of hardcoded Key.X polls, so players can remap them (and use a gamepad) from Settings → Controls.
//
// Defaults are single-sourced HERE, built from the Key/JoyButton/JoyAxis enums and registered into
// the InputMap at runtime — no fragile project.godot literals. Overrides persist in UserPrefs'
// [bindings] section as compact event strings and are re-applied on top of the defaults at boot
// (Apply). Bindings are purely a local input concern (no wire/sim/server involvement), so the
// headless AutoInput() path, determinism, and the dotnet suites are untouched.
public static class InputBindings
{
    public enum Category
    {
        Flight,
        Combat,
        Targeting,
        View,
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
        // InventoryPanel does these on keys of its own while it is open; keys set here work without it.
        new("reload", "Reload from the hold", Category.Combat, "Reload"),
        new("hold_next", "Next item in the hold", Category.Combat, "Next item"),
        new("hold_drop", "Drop the picked item", Category.Combat, "Drop item"),
        new("gun_1", "Gun 1 on or off", Category.Combat, "Gun 1"),
        new("gun_2", "Gun 2 on or off", Category.Combat, "Gun 2"),
        new("gun_3", "Gun 3 on or off", Category.Combat, "Gun 3"),
        new("gun_4", "Gun 4 on or off", Category.Combat, "Gun 4"),
        new("guns_all", "All guns on", Category.Combat, "All guns"),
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
        new("target_order", "Target of my order", Category.Targeting, "Ordered"),
        new("target_clear", "Clear target", Category.Targeting, "Clear"),
        new("drop_order", "Drop my order", Category.Targeting, "Drop order"),
        new("cycle_labels", "Labels: all, normal, target, none", Category.Targeting, "Labels"),
        new("toggle_view", "Cockpit or outside", Category.View, "View"),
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
        new("screen_keys", "Key card", Category.Screens, "Keys"),
        new("screen_map", "Map", Category.Screens, "Map"),
        new("screen_hangar", "Hangar", Category.Screens, "Hangar"),
        new("screen_investment", "Investment", Category.Screens, "Investment"),
        new("screen_team", "Pilots and scores", Category.Screens, "Pilots"),
        new("screen_game", "State of the game", Category.Screens, "Game"),
        new("screen_inventory", "Inventory in flight", Category.Screens, "Inventory"),
    };

    // What can't be changed: the keys of the menus, and the mouse in flight.
    public static readonly (Key Key, string Display, string Short)[] Fixed =
    [
        (Key.Escape, "Free the mouse, then the menu", "Menu"),
        (Key.Enter, "Talk", "Talk"),
    ];

    // ---- Lent keys -----------------------------------------------------------

    // The actions that gave up a key for now, with everything they are bound to.
    private static readonly Dictionary<string, List<InputEvent>> _lent = new();

    // Take these keys away from whatever they do, until TakeBack. The bindings shown and saved don't change.
    public static void Lend(IReadOnlySet<Key> keys)
    {
        EnsureInit();
        TakeBack();
        foreach (Action a in All)
        {
            var events = CurrentEvents(a.Id);
            var left = events.FindAll(e => e is not InputEventKey k || !keys.Contains(k.PhysicalKeycode));
            if (left.Count == events.Count)
                continue;
            if (Input.IsActionPressed(a.Id))
                Input.ActionRelease(a.Id); // its key going up won't be seen
            RegisterEvents(a.Id, left);
            _lent[a.Id] = events;
        }
    }

    public static void TakeBack()
    {
        foreach (var (action, events) in new Dictionary<string, List<InputEvent>>(_lent))
            RegisterEvents(action, events);
    }

    private static Dictionary<string, List<InputEvent>>? _defaults;
    private static bool _initialized;

    // ---- Boot / lazy init ----------------------------------------------------

    // Register the actions + apply persisted overrides. Called at boot (SfxManager._Ready) before
    // any frame reads input; also self-heals via EnsureInit so the settings dialog works in the
    // --ui-showcase boot where SfxManager isn't in the scene.
    public static void Apply() => EnsureInit();

    private static void EnsureInit()
    {
        if (_initialized)
            return;
        _defaults = BuildDefaults();
        // A key the player bound themselves is theirs: a default (one of a later version, say) gives way to it.
        var taken = new HashSet<string>();
        foreach (Action a in All)
            if (UserPrefs.HasBinding(a.Id))
                taken.UnionWith(UserPrefs.GetBinding(a.Id));
        foreach (Action a in All)
            RegisterEvents(a.Id, LoadOrDefault(a.Id));
        _initialized = true;

        List<InputEvent> LoadOrDefault(string action)
        {
            if (UserPrefs.HasBinding(action))
                return DecodeEvents(UserPrefs.GetBinding(action));
            var events = CloneDefaults(action);
            events.RemoveAll(e => Encode(e) is { } key && taken.Contains(key));
            return events;
        }
    }

    // ---- Query / describe ----------------------------------------------------

    // Current events bound to an action, as a fresh mutable list.
    public static List<InputEvent> CurrentEvents(string action)
    {
        EnsureInit();
        if (_lent.TryGetValue(action, out var lent))
            return [.. lent];
        var list = new List<InputEvent>();
        if (InputMap.HasAction(action))
            foreach (InputEvent e in InputMap.ActionGetEvents(action))
                list.Add(e);
        return list;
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
    public static string KeyOf(string action) => Labels(action) is [var first, ..] ? first : "";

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
                RegisterEvents(a.Id, evs);
                Persist(a.Id, evs);
                conflict = a.Id;
            }
        }

        var cur = CurrentEvents(action);
        cur.RemoveAll(e => DeviceClass(e) == cls);
        cur.Add(ev);
        RegisterEvents(action, cur);
        Persist(action, cur);
        return conflict;
    }

    public static void ResetToDefault(string action)
    {
        EnsureInit();
        RegisterEvents(action, CloneDefaults(action));
        UserPrefs.ClearBinding(action);
    }

    public static void ResetAll()
    {
        foreach (Action a in All)
            ResetToDefault(a.Id);
    }

    // The gamepad dead zone setting changed: every action carries its own copy.
    public static void ApplyDeadzone()
    {
        EnsureInit();
        foreach (Action a in All)
            InputMap.ActionSetDeadzone(a.Id, UserPrefs.PadDeadzone);
    }

    // Allegiance's keyboard and mouse layout; gamepad bindings go back to the defaults. Its Shift and Ctrl on a
    // target key are our two held keys. Its other chords and the keys our menus own have no counterpart here, so
    // ripcord is plain R, the probe sits on N and our own target cycle on Y. The primary trigger has no key: the
    // left button always fires in flight.
    public static void ApplyAllegianceKeys()
    {
        EnsureInit();
        var keys = new Dictionary<string, InputEvent[]>
        {
            ["thrust_forward"] = [K(Key.Tab)],
            ["throttle_up"] = [K(Key.Equal), Wheel(MouseButton.WheelUp)],
            ["throttle_down"] = [K(Key.Minus), Wheel(MouseButton.WheelDown)],
            ["strafe_up"] = [K(Key.W)],
            ["strafe_down"] = [K(Key.X)],
            ["fire_primary"] = [],
            ["fire_secondary"] = [],
            ["afterburner"] = [K(Key.Space)],
            ["drop_chaff"] = [K(Key.Z)],
            ["drop_mine"] = [K(Key.C)],
            ["drop_probe"] = [K(Key.N)],
            ["toggle_cloak"] = [K(Key.G)],
            ["toggle_shield"] = [K(Key.Bracketleft)],
            ["cycle_target"] = [K(Key.Y)],
            ["target_nearest"] = [K(Key.Shift)],
            ["target_previous"] = [K(Key.Ctrl)],
            ["target_enemy"] = [K(Key.F)],
            ["target_friendly"] = [K(Key.T)],
            ["target_friendly_base"] = [K(Key.B)],
            ["target_friendly_bomber"] = [K(Key.K)],
            ["engage_autopilot"] = [K(Key.P)],
            ["scope_zoom_in"] = [K(Key.KpAdd), K(Key.Apostrophe)],
            ["scope_zoom_out"] = [K(Key.KpSubtract), K(Key.Semicolon)],
            ["throttle_third"] = [],
            ["throttle_two_thirds"] = [],
        };
        foreach (Action a in All)
        {
            var events = CloneDefaults(a.Id);
            if (keys.TryGetValue(a.Id, out var own))
            {
                events.RemoveAll(e => DeviceClass(e) == "kbm");
                events.InsertRange(0, own);
            }
            RegisterEvents(a.Id, events);
            Persist(a.Id, events);
        }

        static InputEvent K(Key k) => new InputEventKey { PhysicalKeycode = k };
        static InputEvent Wheel(MouseButton b) => new InputEventMouseButton { ButtonIndex = b };
    }

    // ---- Snapshot / revert (for the settings dialog CANCEL) ------------------

    public static Dictionary<string, string[]> SnapshotOverrides()
    {
        EnsureInit();
        var d = new Dictionary<string, string[]>();
        foreach (Action a in All)
            d[a.Id] = EncodeEvents(CurrentEvents(a.Id));
        return d;
    }

    public static void RestoreOverrides(Dictionary<string, string[]> snapshot)
    {
        EnsureInit();
        foreach (Action a in All)
        {
            if (!snapshot.TryGetValue(a.Id, out string[]? enc))
                continue;
            var evs = DecodeEvents(enc);
            RegisterEvents(a.Id, evs);
            Persist(a.Id, evs);
        }
    }

    // Turn a raw captured event into the canonical event to bind, or null if it isn't a valid
    // single binding (release/echo, mouse motion, wheel, tiny stick deflection). Used by the
    // settings dialog's capture mode.
    public static InputEvent? NormalizeCaptured(InputEvent e)
    {
        switch (e)
        {
            case InputEventKey { Pressed: true, Echo: false } k:
                Key pk = k.PhysicalKeycode != Key.None ? k.PhysicalKeycode : k.Keycode;
                return pk == Key.None ? null : new InputEventKey { PhysicalKeycode = pk };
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

    private static void RegisterEvents(string action, List<InputEvent> events)
    {
        _lent.Remove(action);
        if (!InputMap.HasAction(action))
            InputMap.AddAction(action, UserPrefs.PadDeadzone); // keys and buttons ignore it
        InputMap.ActionEraseEvents(action);
        foreach (InputEvent e in events)
            InputMap.ActionAddEvent(action, e);
    }

    // Persist an action's events, but drop the row entirely when it matches the default so
    // RESTORE DEFAULTS (and rebinding back to default) leaves a clean settings.cfg.
    private static void Persist(string action, List<InputEvent> events)
    {
        string[] enc = EncodeEvents(events);
        string[] def = EncodeEvents(CloneDefaults(action));
        if (SequenceEqual(enc, def))
            UserPrefs.ClearBinding(action);
        else
            UserPrefs.SetBinding(action, enc);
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
                return new InputEventKey { PhysicalKeycode = (Key)int.Parse(p[1]) };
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
                    _ => OS.GetKeycodeString(pk),
                };
                return string.IsNullOrEmpty(s) ? null : s;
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

    // ---- Default bindings (single source of truth) ---------------------------

    private static Dictionary<string, List<InputEvent>> BuildDefaults()
    {
        var d = new Dictionary<string, List<InputEvent>>();

        void Add(string a, InputEvent e)
        {
            if (!d.TryGetValue(a, out var list))
                d[a] = list = new List<InputEvent>();
            list.Add(e);
        }
        void K(string a, Key k) => Add(a, new InputEventKey { PhysicalKeycode = k });
        void Pad(string a, JoyButton b) => Add(a, new InputEventJoypadButton { ButtonIndex = b });
        void Ax(string a, JoyAxis ax, float sign) => Add(a, new InputEventJoypadMotion { Axis = ax, AxisValue = sign });

        // Flight (keyboard defaults preserve today's ShipController.Axis() layout; joypad = a
        // conventional flight-stick starter mapping, easy to retune here).
        K("thrust_forward", Key.W);
        Ax("thrust_forward", JoyAxis.TriggerRight, 1f);
        K("thrust_back", Key.S);
        Ax("thrust_back", JoyAxis.TriggerLeft, 1f);
        K("strafe_left", Key.A);
        Pad("strafe_right", JoyButton.DpadRight);
        K("strafe_right", Key.D);
        Pad("strafe_left", JoyButton.DpadLeft);
        K("strafe_up", Key.X);
        K("strafe_down", Key.Z);
        K("yaw_left", Key.Left);
        Ax("yaw_left", JoyAxis.LeftX, -1f);
        K("yaw_right", Key.Right);
        Ax("yaw_right", JoyAxis.LeftX, 1f);
        K("pitch_up", Key.Up);
        Ax("pitch_up", JoyAxis.LeftY, -1f);
        K("pitch_down", Key.Down);
        Ax("pitch_down", JoyAxis.LeftY, 1f);
        K("roll_right", Key.E);
        Ax("roll_right", JoyAxis.RightX, 1f);
        K("roll_left", Key.Q);
        Ax("roll_left", JoyAxis.RightX, -1f);

        // The held throttle and its companions. No pad defaults: every button is taken.
        K("throttle_up", Key.Bracketright);
        K("throttle_down", Key.Bracketleft);
        K("throttle_zero", Key.Backspace);
        K("throttle_third", Key.Semicolon);
        K("throttle_two_thirds", Key.Apostrophe);
        K("throttle_full", Key.Backslash);
        K("match_speed", Key.M);
        K("vector_lock", Key.L);
        K("roll_modifier", Key.Alt);

        // Combat.
        K("fire_primary", Key.Space);
        Pad("fire_primary", JoyButton.RightShoulder);
        K("fire_secondary", Key.F);
        Pad("fire_secondary", JoyButton.LeftShoulder);
        K("afterburner", Key.Shift);
        Pad("afterburner", JoyButton.A);
        K("drop_chaff", Key.C);
        Pad("drop_chaff", JoyButton.B);
        K("drop_mine", Key.B);
        Pad("drop_mine", JoyButton.X);
        K("drop_probe", Key.G);
        Pad("drop_probe", JoyButton.Y);
        // Cloak: a TOGGLE (ShipController latches it and sends the level every tick). K and the left
        // stick click (L3) were both unbound.
        K("toggle_cloak", Key.K);
        Pad("toggle_cloak", JoyButton.LeftStick);
        // A carrier's shield closes its bay. No pad default: every button is taken.
        K("toggle_shield", Key.P);
        // Targeting: Allegiance's letters where ours are free (U O I H J). Friendly fighters, bombers and
        // constructors have no key. P stays out of it: Ctrl+P is a debug key, and Ctrl is held for Previous.
        K("cycle_target", Key.Tab);
        Pad("cycle_target", JoyButton.RightStick);
        K("target_nearest", Key.Quoteleft);
        K("target_previous", Key.Ctrl);
        K("target_enemy", Key.N);
        K("target_enemy_fighter", Key.Comma);
        K("target_enemy_bomber", Key.O);
        K("target_enemy_miner", Key.I);
        K("target_enemy_constructor", Key.Key4);
        K("target_enemy_base", Key.U);
        K("target_friendly", Key.Y);
        K("target_friendly_miner", Key.H);
        K("target_friendly_pod", Key.J);
        K("target_friendly_base", Key.Period);
        K("target_attacker", Key.Key5);
        K("target_reticle", Key.Key6);
        K("target_order", Key.Key7);
        K("target_clear", Key.Key2);
        K("drop_order", Key.Delete);
        K("cycle_labels", Key.F2);
        // Autopilot toggle: T on keyboard; D-pad Down on the pad (D-pad Up is Toggle View, the
        // other D-pad directions strafe, so Down is the one unused D-pad button).
        K("engage_autopilot", Key.T);
        Pad("engage_autopilot", JoyButton.DpadDown);
        // Ripcord: R jumps to the nearest receiver, R again cancels. No pad default: every button is taken.
        K("ripcord", Key.R);

        // View (scope zoom stays keyboard-only by default — a niche control).
        K("toggle_view", Key.V);
        Pad("toggle_view", JoyButton.DpadUp);
        K("look_left", Key.Key8);
        K("look_left", Key.Kp4);
        K("look_back", Key.Key9);
        K("look_back", Key.Kp2);
        K("look_right", Key.Key0);
        K("look_right", Key.Kp6);
        K("view_target", Key.Key1);
        K("view_missile", Key.F7);
        K("view_flyby", Key.F8);
        K("view_orbit", Key.F10);
        K("view_track", Key.F12); // F11 is macOS's Show Desktop

        // Screens: all on Allegiance's keys.
        K("screen_keys", Key.F1);
        K("screen_map", Key.F3);
        K("screen_hangar", Key.F4);
        K("screen_investment", Key.F5);
        K("screen_team", Key.F6);
        K("screen_game", Key.Slash);
        K("screen_inventory", Key.Key3); // closed with Esc: a 3 is its third line
        K("scope_zoom_in", Key.Equal);
        Add("scope_zoom_in", new InputEventKey { PhysicalKeycode = Key.KpAdd });
        K("scope_zoom_out", Key.Minus);
        Add("scope_zoom_out", new InputEventKey { PhysicalKeycode = Key.KpSubtract });

        return d;
    }
}
