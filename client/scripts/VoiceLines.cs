using System.Collections.Generic;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

// Which spoken lines belong to an alert, a SpokenMessage or a quick call, as file names in client/assets/audio without "voice_" and ".ogg".
// A line there is no recording of is simply not said. Pure (no Godot): tests/VoiceTest checks it against the files.
public static class VoiceLines
{
    // `baseModel` = the model of the base type the alert is about ("ic_outpost"), which all its tiers share; null = none.
    public static string[] Of(in AlertMessage alert, string? baseModel)
    {
        string station = baseModel?[(baseModel.IndexOf('_') + 1)..] ?? "";
        string fate = alert.Captured ? "captured" : "destroyed";
        return alert.Kind switch
        {
            AlertKind.BaseAttacked when station != "" => [$"alert_{station}_attacked"],
            AlertKind.ConstructorAttacked when station != "" => [$"alert_{station}_constructor_attacked"],
            // Allegiance says a base and its constructor lost in the same words.
            AlertKind.ConstructorLost when station != "" => [$"alert_{station}_destroyed"],
            AlertKind.BaseLost when station != "" => [$"alert_{station}_{fate}"],
            AlertKind.SectorLost when station != "" => [$"alert_{station}_{fate}", "alert_sector_lost"],
            AlertKind.SectorLost => ["alert_sector_lost"],
            AlertKind.EnemyBaseLost when station != "" => [$"alert_enemy_{station}_{fate}"],
            AlertKind.MinerAttacked => ["alert_miner_attacked"],
            AlertKind.MinerLost => ["alert_miner_destroyed"],
            AlertKind.CarrierAttacked => ["alert_carrier_attacked"],
            AlertKind.CarrierLost => ["alert_carrier_destroyed"],
            AlertKind.SectorSecured => ["alert_sector_secured"],
            AlertKind.ResearchDone => ["alert_research_done"],
            AlertKind.ThreatSpotted => (AlertThreat)alert.About switch
            {
                AlertThreat.Bomber => ["alert_bomber_spotted"],
                AlertThreat.Carrier => ["alert_carrier_spotted"],
                AlertThreat.Capital => ["alert_capital_spotted"],
                AlertThreat.Transport => ["alert_transport_spotted"],
                _ => [],
            },
            _ => [],
        };
    }

    // `baseModel` as above, for a base that stands. Null = nothing to say. A "ship_" line is the pilot's own ship speaking.
    public static string? Of(in SpokenMessage said, string? baseModel) =>
        (SpokenLine)said.Line switch
        {
            SpokenLine.HoldFull => "ship_hold_full",
            SpokenLine.NoRipcord => "ship_no_ripcord",
            SpokenLine.DroneUnderstood => "drone_understood",
            SpokenLine.DroneOnItsWay => "drone_on_its_way",
            SpokenLine.DroneCannot => "drone_cannot",
            SpokenLine.ConstructorWrongRock => "drone_constructor_wrong_rock",
            SpokenLine.MinerReady => "drone_miner_ready",
            SpokenLine.MinerWantsRock => "drone_miner_wants_rock",
            SpokenLine.MinerDamaged => "drone_miner_damaged",
            SpokenLine.ConstructorWantsRock => (RockClass)said.About switch
            {
                RockClass.Carbonaceous => "drone_constructor_wants_carbonaceous",
                RockClass.Silicon => "drone_constructor_wants_silicon",
                RockClass.Uranium => "drone_constructor_wants_uranium",
                RockClass.Helium3 => "drone_constructor_wants_helium",
                _ => "drone_constructor_wants_rock",
            },
            SpokenLine.ConstructorNoSite => "drone_constructor_no_site",
            SpokenLine.LayerWantsPlace => (WeaponKind)said.About == WeaponKind.Mine
                ? "drone_layer_wants_minefield"
                : "drone_layer_wants_tower",
            SpokenLine.BaseBuilt when baseModel is not null => $"alert_{baseModel[(baseModel.IndexOf('_') + 1)..]}_built",
            SpokenLine.MinefieldLaid => "drone_minefield_laid",
            _ => null,
        };

    // By QuickCalls id; null = never recorded.
    public static string? OfCall(ushort call) => Calls.GetValueOrDefault(call);

    private static readonly Dictionary<ushort, string> Calls = new()
    {
        { 1, "call_attack_target" },
        { 2, "call_attack_base" },
        { 3, "call_attack_miners" },
        { 4, "call_attack_constructor" },
        { 5, "call_attack_bombers" },
        { 6, "call_attack_capital" },
        { 7, "call_attack_fighters" },
        { 8, "call_need_offense" },
        { 20, "call_defend_base" },
        { 21, "call_defend_miners" },
        { 22, "call_defend_constructor" },
        { 23, "call_defend_bombers" },
        { 24, "call_inbound_bomber" },
        { 25, "call_inbound_capital" },
        { 26, "call_inbound_fighters" },
        { 27, "call_need_defense" },
        { 40, "call_need_help" },
        { 41, "call_cover_me" },
        { 42, "call_need_rescue" },
        { 43, "call_need_repairs" },
        { 44, "call_need_gunners" },
        { 45, "call_need_scouts" },
        { 46, "call_need_bombers" },
        { 47, "call_need_miners" },
        { 48, "call_need_objective" },
        { 60, "call_found_base" },
        { 61, "call_found_miners" },
        { 62, "call_found_constructor" },
        { 63, "call_found_ships" },
        { 64, "call_found_helium" },
        { 66, "call_gate_mined" },
        { 67, "call_cloaked" },
        { 80, "call_form_on_wing" },
        { 81, "call_follow_me" },
        { 82, "call_wait_for_signal" },
        { 83, "call_go_go_go" },
        { 84, "call_stay_together" },
        { 85, "call_stay_on_target" },
        { 86, "call_retreat" },
        { 87, "call_camp_gate" },
        { 88, "call_ripcording" },
        { 100, "call_affirmative" },
        { 101, "call_negative" },
        { 102, "call_on_my_way" },
        { 103, "call_on_it" },
        { 104, "call_busy" },
        { 105, "call_objective_complete" },
        { 106, "call_thanks" },
        { 107, "call_nice_work" },
        { 108, "call_sorry" },
    };
}
