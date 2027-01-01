namespace StellarAllegiance.Shared;

// The quick chat menu: short calls picked with two digits, each able to point at something. Chosen from Allegiance's
// own menu (quickchat.mdl). An id goes over the wire and never changes its meaning; the order here is the menu's.
public static class QuickCalls
{
    public enum Menu : byte
    {
        Attack,
        Defend,
        Need,
        Found,
        Tactics,
        Answer,
    }

    // What a call points at, if there is one.
    public enum Points : byte
    {
        Nothing,
        EnemyTarget, // the caller's target, when it is an enemy's
        FriendlyTarget, // ... when it is ours
        AnyTarget,
        Attacker, // who is hurting the caller most
        Caller,
    }

    public readonly record struct Call(ushort Id, Menu Menu, string Text, Points Points = Points.Nothing);

    public static readonly Menu[] Menus = Enum.GetValues<Menu>();

    public static readonly Call[] All =
    [
        new(1, Menu.Attack, "Attack my target!", Points.EnemyTarget),
        new(2, Menu.Attack, "Attack their base.", Points.EnemyTarget),
        new(3, Menu.Attack, "Attack their miners.", Points.EnemyTarget),
        new(4, Menu.Attack, "Attack their constructor.", Points.EnemyTarget),
        new(5, Menu.Attack, "Attack the bombers.", Points.EnemyTarget),
        new(6, Menu.Attack, "Attack the capital ship.", Points.EnemyTarget),
        new(7, Menu.Attack, "Attack the fighters.", Points.EnemyTarget),
        new(8, Menu.Attack, "Need more pilots on offense!"),
        new(20, Menu.Defend, "Defend our base.", Points.FriendlyTarget),
        new(21, Menu.Defend, "Defend our miners.", Points.FriendlyTarget),
        new(22, Menu.Defend, "Defend our constructor.", Points.FriendlyTarget),
        new(23, Menu.Defend, "Defend our bombers.", Points.FriendlyTarget),
        new(24, Menu.Defend, "Inbound enemy bomber!", Points.EnemyTarget),
        new(25, Menu.Defend, "Inbound enemy capital ship!", Points.EnemyTarget),
        new(26, Menu.Defend, "Inbound enemy fighters!", Points.EnemyTarget),
        new(27, Menu.Defend, "Need more pilots on defense!"),
        new(40, Menu.Need, "I need help!", Points.Attacker),
        new(41, Menu.Need, "Cover me!", Points.Caller),
        new(42, Menu.Need, "I need rescue!", Points.Caller),
        new(43, Menu.Need, "I need repairs.", Points.Caller),
        new(44, Menu.Need, "I need gunners for my turrets!", Points.Caller),
        new(45, Menu.Need, "We need scouts."),
        new(46, Menu.Need, "We need bombers."),
        new(47, Menu.Need, "We need miners."),
        new(48, Menu.Need, "I need an objective."),
        new(60, Menu.Found, "I've found their base.", Points.EnemyTarget),
        new(61, Menu.Found, "Found enemy miners.", Points.EnemyTarget),
        new(62, Menu.Found, "Found an enemy constructor.", Points.EnemyTarget),
        new(63, Menu.Found, "Found enemy ships.", Points.EnemyTarget),
        new(64, Menu.Found, "Found helium-3.", Points.AnyTarget),
        new(65, Menu.Found, "Look at my target.", Points.AnyTarget),
        new(66, Menu.Found, "The gate is mined!"),
        new(67, Menu.Found, "He cloaked!", Points.EnemyTarget),
        new(80, Menu.Tactics, "Form on my wing.", Points.Caller),
        new(81, Menu.Tactics, "Follow me!", Points.Caller),
        new(82, Menu.Tactics, "Wait for my signal."),
        new(83, Menu.Tactics, "Go, go, go!"),
        new(84, Menu.Tactics, "Stay together."),
        new(85, Menu.Tactics, "Stay on target."),
        new(86, Menu.Tactics, "Retreat!"),
        new(87, Menu.Tactics, "Camp the gate!"),
        new(88, Menu.Tactics, "Ripcording!", Points.Caller),
        new(100, Menu.Answer, "Affirmative."),
        new(101, Menu.Answer, "Negative."),
        new(102, Menu.Answer, "On my way."),
        new(103, Menu.Answer, "I'm on it."),
        new(104, Menu.Answer, "I'm busy."),
        new(105, Menu.Answer, "Objective complete."),
        new(106, Menu.Answer, "Thanks!"),
        new(107, Menu.Answer, "Nice work!"),
        new(108, Menu.Answer, "Sorry!"),
    ];

    private static readonly Dictionary<ushort, Call> ById = All.ToDictionary(c => c.Id);

    public static Call? Find(ushort id) => ById.TryGetValue(id, out var call) ? call : null;

    // At most nine, so each has a digit.
    public static Call[] In(Menu menu) => [.. All.Where(c => c.Menu == menu)];
}
