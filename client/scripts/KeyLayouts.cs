using System.Collections.Generic;
using Godot;

// The key layouts to choose from in Settings > Controls. The order is the one on screen; the names are saved.
public enum KeyLayout
{
    AllegianceOriginal, // for everybody who hasn't chosen
    Stellar,
}

// What each layout binds: InputBindings puts the player's own changes on top, which are kept for each layout by itself.
public static class KeyLayouts
{
    public static readonly string[] Names = ["Allegiance Original", "Stellar"];

    public static Dictionary<string, List<InputEvent>> Build(KeyLayout layout) =>
        layout == KeyLayout.Stellar ? Stellar() : AllegianceOriginal();

    private static Dictionary<string, List<InputEvent>> AllegianceOriginal()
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

        // Keyboard and mouse follow Allegiance's own default map (artwork-full/defaultinputmap.mdl). Look there before
        // giving something new a key. Its Shift and Ctrl on a target key are our two held keys. What it has no key for
        // sits on a free one: the probe on 3, our target cycle on 1, a carrier's shield on F2, the cameras. We have no
        // chords, so ripcord is plain R, not Ctrl+R. In flight the left mouse button always fires and the right one
        // launches missiles (ShipController), so neither needs a key.

        // Flight. The gamepad gets a conventional starter mapping.
        K("thrust_forward", Key.Tab);
        Ax("thrust_forward", JoyAxis.TriggerRight, 1f);
        K("thrust_back", Key.S);
        Ax("thrust_back", JoyAxis.TriggerLeft, 1f);
        K("strafe_left", Key.A);
        Pad("strafe_right", JoyButton.DpadRight);
        K("strafe_right", Key.D);
        Pad("strafe_left", JoyButton.DpadLeft);
        K("strafe_up", Key.W);
        K("strafe_down", Key.X);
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
        K("throttle_up", Key.Equal);
        Add("throttle_up", new InputEventMouseButton { ButtonIndex = MouseButton.WheelUp });
        K("throttle_down", Key.Minus);
        Add("throttle_down", new InputEventMouseButton { ButtonIndex = MouseButton.WheelDown });
        K("throttle_zero", Key.Backspace);
        K("throttle_full", Key.Backslash);
        K("match_speed", Key.M);
        K("vector_lock", Key.L);
        K("roll_modifier", Key.Alt);

        // Combat.
        Pad("fire_primary", JoyButton.RightShoulder);
        Pad("fire_secondary", JoyButton.LeftShoulder);
        K("afterburner", Key.Space);
        Pad("afterburner", JoyButton.A);
        K("drop_chaff", Key.Z);
        Pad("drop_chaff", JoyButton.B);
        K("drop_mine", Key.C);
        Pad("drop_mine", JoyButton.X);
        K("drop_probe", Key.Key3);
        Pad("drop_probe", JoyButton.Y);
        // Cloak: a TOGGLE (ShipController latches it and sends the level every tick).
        K("toggle_cloak", Key.G);
        Pad("toggle_cloak", JoyButton.LeftStick);
        // A carrier's shield closes its bay. No pad default: every button is taken.
        K("toggle_shield", Key.F2);
        // Targeting. Friendly fighters and constructors have no key.
        K("cycle_target", Key.Key1);
        Pad("cycle_target", JoyButton.RightStick);
        K("target_nearest", Key.Shift);
        K("target_previous", Key.Ctrl);
        K("target_enemy", Key.F);
        K("target_enemy_fighter", Key.Comma);
        K("target_enemy_bomber", Key.O);
        K("target_enemy_miner", Key.I);
        K("target_enemy_constructor", Key.Key4);
        K("target_enemy_base", Key.U);
        K("target_friendly", Key.T);
        K("target_friendly_bomber", Key.K);
        K("target_friendly_miner", Key.H);
        K("target_friendly_pod", Key.J);
        K("target_friendly_base", Key.B);
        K("target_attacker", Key.Key5);
        K("target_reticle", Key.Key6);
        K("target_order", Key.Key7);
        K("target_clear", Key.Key2);
        K("cycle_labels", Key.Period);
        // Autopilot toggle: D-pad Down on the pad (D-pad Up is Toggle View, the
        // other D-pad directions strafe, so Down is the one unused D-pad button).
        K("engage_autopilot", Key.P);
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
        K("view_target", Key.End);
        K("view_missile", Key.F7);
        K("view_flyby", Key.F8);
        K("view_orbit", Key.F10);
        K("view_track", Key.F12); // F11 is macOS's Show Desktop

        // The team. The prompts for an order and a vote name their keys on the HUD (AnswerPrompt): the first one here.
        K("quick_chat", Key.Quoteleft);
        K("accept_order", Key.Bracketleft);
        K("accept_order", Key.Insert);
        K("drop_order", Key.Bracketright);
        K("drop_order", Key.Delete);
        K("vote_yes", Key.Y);
        K("vote_no", Key.N);

        // Screens: on Allegiance's keys. Its F4 is the hangar in a base and the inventory in flight. Its keys for single
        // guns (1 to 4) and the next hold item (comma) are taken by ours here; the inventory has them while it is open.
        K("screen_keys", Key.F1);
        K("screen_map", Key.F3);
        K("screen_inventory", Key.F4);
        K("screen_hangar", Key.Home); // to look around in flight: docked, it opens by itself
        K("screen_investment", Key.F5);
        K("screen_team", Key.F6);
        K("screen_game", Key.Slash);
        K("scope_zoom_in", Key.Apostrophe);
        Add("scope_zoom_in", new InputEventKey { PhysicalKeycode = Key.KpAdd });
        K("scope_zoom_out", Key.Semicolon);
        Add("scope_zoom_out", new InputEventKey { PhysicalKeycode = Key.KpSubtract });

        return d;
    }

    // Our own, in the way of today's games: W is the throttle, Space fires, Shift boosts. Everything not named here, the
    // gamepad too, is as in the original: a new action needs a key that is free in both.
    private static Dictionary<string, List<InputEvent>> Stellar()
    {
        var keys = new Dictionary<string, Key[]>
        {
            ["thrust_forward"] = [Key.W],
            ["strafe_up"] = [Key.X],
            ["strafe_down"] = [Key.Z],
            ["throttle_up"] = [Key.Bracketright],
            ["throttle_down"] = [Key.Bracketleft],
            ["throttle_third"] = [Key.Semicolon],
            ["throttle_two_thirds"] = [Key.Apostrophe],
            ["fire_primary"] = [Key.Space],
            ["fire_secondary"] = [Key.F],
            ["afterburner"] = [Key.Shift],
            ["drop_chaff"] = [Key.C],
            ["drop_mine"] = [Key.B],
            ["drop_probe"] = [Key.G],
            ["toggle_cloak"] = [Key.K],
            ["toggle_shield"] = [Key.P],
            ["engage_autopilot"] = [Key.T],
            ["cycle_target"] = [Key.Tab],
            ["target_nearest"] = [Key.Key3],
            ["target_enemy"] = [Key.N],
            ["target_friendly"] = [Key.Y],
            ["target_friendly_bomber"] = [],
            ["target_friendly_base"] = [Key.Period],
            ["cycle_labels"] = [Key.F2],
            ["view_target"] = [Key.Key1],
            ["scope_zoom_in"] = [Key.Equal, Key.KpAdd],
            ["scope_zoom_out"] = [Key.Minus, Key.KpSubtract],
            ["screen_hangar"] = [Key.Insert],
            ["accept_order"] = [Key.Pageup],
            ["drop_order"] = [Key.Pagedown, Key.Delete],
            ["vote_yes"] = [Key.Home],
            ["vote_no"] = [Key.End],
        };
        var d = AllegianceOriginal();
        foreach (var (action, own) in keys)
        {
            if (!d.TryGetValue(action, out var events))
                d[action] = events = [];
            events.RemoveAll(e => e is InputEventKey or InputEventMouseButton);
            for (int i = 0; i < own.Length; i++)
                events.Insert(i, new InputEventKey { PhysicalKeycode = own[i] });
        }
        return d;
    }
}
