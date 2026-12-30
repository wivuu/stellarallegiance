using Godot;

// The InputMap names of InputBindings.All, ready for Godot. A name written as a string is converted to a StringName
// on every call, and those are slow for the garbage collector to clean up: the controls are read every frame, some
// of them on every mouse movement.
public static class InputNames
{
    public static readonly StringName ThrustForward = "thrust_forward";
    public static readonly StringName ThrustBack = "thrust_back";
    public static readonly StringName ThrottleUp = "throttle_up";
    public static readonly StringName ThrottleDown = "throttle_down";
    public static readonly StringName ThrottleZero = "throttle_zero";
    public static readonly StringName ThrottleThird = "throttle_third";
    public static readonly StringName ThrottleTwoThirds = "throttle_two_thirds";
    public static readonly StringName ThrottleFull = "throttle_full";
    public static readonly StringName MatchSpeed = "match_speed";
    public static readonly StringName VectorLock = "vector_lock";
    public static readonly StringName StrafeLeft = "strafe_left";
    public static readonly StringName StrafeRight = "strafe_right";
    public static readonly StringName StrafeUp = "strafe_up";
    public static readonly StringName StrafeDown = "strafe_down";
    public static readonly StringName YawLeft = "yaw_left";
    public static readonly StringName YawRight = "yaw_right";
    public static readonly StringName PitchUp = "pitch_up";
    public static readonly StringName PitchDown = "pitch_down";
    public static readonly StringName RollLeft = "roll_left";
    public static readonly StringName RollRight = "roll_right";
    public static readonly StringName RollModifier = "roll_modifier";
    public static readonly StringName FirePrimary = "fire_primary";
    public static readonly StringName FireSecondary = "fire_secondary";
    public static readonly StringName Afterburner = "afterburner";
    public static readonly StringName DropChaff = "drop_chaff";
    public static readonly StringName DropMine = "drop_mine";
    public static readonly StringName DropProbe = "drop_probe";
    public static readonly StringName ToggleCloak = "toggle_cloak";
    public static readonly StringName ToggleShield = "toggle_shield";
    public static readonly StringName EngageAutopilot = "engage_autopilot";
    public static readonly StringName Ripcord = "ripcord";
    public static readonly StringName CycleTarget = "cycle_target";
    public static readonly StringName TargetNearest = "target_nearest";
    public static readonly StringName TargetPrevious = "target_previous";
    public static readonly StringName TargetEnemy = "target_enemy";
    public static readonly StringName TargetEnemyFighter = "target_enemy_fighter";
    public static readonly StringName TargetEnemyBomber = "target_enemy_bomber";
    public static readonly StringName TargetEnemyMiner = "target_enemy_miner";
    public static readonly StringName TargetEnemyConstructor = "target_enemy_constructor";
    public static readonly StringName TargetEnemyBase = "target_enemy_base";
    public static readonly StringName TargetFriendly = "target_friendly";
    public static readonly StringName TargetFriendlyFighter = "target_friendly_fighter";
    public static readonly StringName TargetFriendlyBomber = "target_friendly_bomber";
    public static readonly StringName TargetFriendlyMiner = "target_friendly_miner";
    public static readonly StringName TargetFriendlyConstructor = "target_friendly_constructor";
    public static readonly StringName TargetFriendlyPod = "target_friendly_pod";
    public static readonly StringName TargetFriendlyBase = "target_friendly_base";
    public static readonly StringName TargetAttacker = "target_attacker";
    public static readonly StringName TargetReticle = "target_reticle";
    public static readonly StringName TargetOrder = "target_order";
    public static readonly StringName TargetClear = "target_clear";
    public static readonly StringName DropOrder = "drop_order";
    public static readonly StringName CycleLabels = "cycle_labels";
    public static readonly StringName ToggleView = "toggle_view";
    public static readonly StringName LookLeft = "look_left";
    public static readonly StringName LookRight = "look_right";
    public static readonly StringName LookBack = "look_back";
    public static readonly StringName ViewTarget = "view_target";
    public static readonly StringName ViewMissile = "view_missile";
    public static readonly StringName ViewFlyby = "view_flyby";
    public static readonly StringName ViewOrbit = "view_orbit";
    public static readonly StringName ViewTrack = "view_track";
    public static readonly StringName ScreenKeys = "screen_keys";
    public static readonly StringName ScreenMap = "screen_map";
    public static readonly StringName ScreenHangar = "screen_hangar";
    public static readonly StringName ScreenTeam = "screen_team";
    public static readonly StringName ScreenInvestment = "screen_investment";
    public static readonly StringName ScreenGame = "screen_game";
    public static readonly StringName ScopeZoomIn = "scope_zoom_in";
    public static readonly StringName ScopeZoomOut = "scope_zoom_out";
}
