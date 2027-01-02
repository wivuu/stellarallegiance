using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Ui;

// ── THE PROMPTS AT THE TOP LEFT ──────────────────────────────────────────────
// (in the hangar further down the left edge, as the sector map is in that corner)
// What waits for a yes or no: the vote on our side, then the order we were just given, each with its own two keys. The vote
// goes first because its time runs out. An order we accepted stays there until it is done.
// A teammate who is short for a ship comes after an order that waits, as both use its keys.
// The Hud puts it over every screen, since a vote also concerns the pilots in the hangar.
public sealed partial class AnswerPrompt : Control
{
    private const float Step = 19f;

    private GameNetClient _net = null!;
    private TargetMarkers _markers = null!;
    private DefRegistry _defs = null!;
    private ushort _heard; // the last order that sounded
    private int _heardFrom = -1; // whose request for money sounded last

    // Whether there is something up there, for the shading behind it.
    public bool Shown { get; private set; }

    public void Init(GameNetClient net, TargetMarkers markers, DefRegistry defs)
    {
        (_net, _markers, _defs) = (net, markers, defs);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        UiFonts.EnsureLoaded();
    }

    public override void _Process(double delta)
    {
        if (_net.Link.Order is null)
            _heard = 0; // another server counts from 1 again
        else if (_net.Link.Order is { } order && order.OrderId != _heard)
        {
            _heard = order.OrderId;
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.OrderReceived);
        }
        var wanted = Wanted();
        int from = wanted?.Request.Pilot ?? -1;
        if (from != _heardFrom && from >= 0)
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.OrderReceived);
        _heardFrom = from;
        if (!Chat.Capturing && !InputGate.Typing(this) && !SettingsDialog.Active && !EscapeMenu.Active)
        {
            if (Input.IsActionJustPressed(InputNames.VoteYes))
                Vote(true);
            else if (Input.IsActionJustPressed(InputNames.VoteNo))
                Vote(false);
            bool accept = Input.IsActionJustPressed(InputNames.AcceptOrder);
            if (accept || Input.IsActionJustPressed(InputNames.DropOrder))
            {
                if (wanted is var (request, _))
                {
                    _net.AnswerMoneyRequest(request, pay: accept);
                    Sound(accept);
                }
                else if (accept)
                    Accept();
                else
                    Drop();
            }
        }
        QueueRedraw();
    }

    private static bool Covered => MatchFinale.Active || Lobby.Active;

    // The request for money that is up there. While it is, the two keys answer it.
    private (MoneyRequestMessage Request, string Name)? Wanted() =>
        Covered || (_markers.OrderLine() is not null && !_net.Link.OrderAccepted) ? null : _net.MoneyWanted;

    private void Vote(bool yes)
    {
        if (_net.Link.Ballot is not { Vote.Voted: false })
            return;
        _net.Vote(yes);
        Sound(yes);
    }

    private void Accept()
    {
        if (_markers.OrderLine() is null || _net.Link.OrderAccepted)
            return;
        _net.AnswerOrder(true);
        Sound(true);
    }

    // Declines a new order, drops an accepted one.
    private void Drop()
    {
        HudAlerts.Say(
            _net.Link.Order is null ? "You have no order"
            : _net.Link.OrderAccepted ? "Order dropped"
            : "Order declined"
        );
        if (_net.Link.Order is null)
            return;
        _net.DropOrder();
        Sound(false);
    }

    private static void Sound(bool yes) =>
        SfxManager.Instance?.PlayUi(yes ? SfxManager.SfxId.UiAccept : SfxManager.SfxId.UiCancel);

    public override void _Draw()
    {
        bool docked = ShipLoadout.Active && !SectorOverview.Active;
        var at = docked ? new Vector2(30f, Size.Y * 0.57f) : new Vector2(HudLayout.Side, HudLayout.Top + 22f);
        Shown = false;
        if (Covered)
            return;
        if (_net.Link.Ballot is var (vote, left))
        {
            Back(3);
            at = DrawVote(this, at, vote, left);
            Shown = true;
        }
        if (_markers.OrderLine() is { } order && _net.Link.Order is { } given)
        {
            Back(4);
            at = DrawOrder(this, at, given.From ?? "", order.Text, order.Where, _net.Link.OrderAccepted);
            Shown = true;
        }
        if (Wanted() is var (request, name))
        {
            if (docked)
                at.Y = Mathf.Max(at.Y, Size.Y * 0.65f); // that teammate's ship is in the list above, with its seats
            Back(2);
            string ship = _defs.TryGetShipDef(request.ClassId, out var def) ? def.Name : "ship";
            DrawMoneyRequest(this, at, name, ship, request.Amount);
            Shown = true;
        }

        // A side with many bases has their list behind it there.
        void Back(int lines)
        {
            if (docked)
                DrawRect(
                    new Rect2(at - new Vector2(12f, 20f), new Vector2(338f, lines * Step + 14f)),
                    DesignTokens.PanelSolid
                );
        }
    }

    // All return where the next thing below goes.
    public static Vector2 DrawVote(CanvasItem ci, Vector2 at, in BallotMessage vote, double left)
    {
        bool resign = vote.Kind == BallotMessage.KindResign;
        HudDraw.Text(
            ci,
            at,
            $"{vote.Proposer} calls a vote, {Mathf.CeilToInt((float)left)} s left",
            DesignTokens.Text2,
            HudDraw.SmallSize
        );
        at.Y += Step;
        HudDraw.Text(
            ci,
            at,
            resign ? "Give up the match?" : $"Make {vote.Proposer} the commander?",
            DesignTokens.Warn,
            HudDraw.NameSize
        );
        at.Y += Step;
        string tally = $"{vote.Yes} yes, {vote.No} no, {vote.Waiting} to go";
        if (vote.Voted)
            HudDraw.Text(ci, at, tally, DesignTokens.Text2, HudDraw.SmallSize);
        else
        {
            float x = DrawKeys(ci, at, ("vote_yes", "yes"), ("vote_no", "no"));
            HudDraw.Text(ci, new Vector2(x, at.Y), tally, DesignTokens.Text2, HudDraw.SmallSize);
        }
        return at + new Vector2(0f, Step * 1.8f);
    }

    public static Vector2 DrawOrder(CanvasItem ci, Vector2 at, string from, string text, string where, bool accepted)
    {
        string title =
            accepted ? "Your order"
            : from.Length > 0 ? $"Order from {from}"
            : "New order";
        HudDraw.Text(ci, at, title, DesignTokens.Text2, HudDraw.SmallSize);
        at.Y += Step;
        HudDraw.Text(ci, at, text, accepted ? DesignTokens.TextHi : DesignTokens.Warn, HudDraw.NameSize);
        at.Y += Step - 2f;
        HudDraw.Text(ci, at, where, DesignTokens.Text2, HudDraw.SmallSize);
        at.Y += Step;
        if (!accepted)
            DrawKeys(ci, at, ("accept_order", "accept"), ("drop_order", "decline"));
        return at + new Vector2(0f, Step * 1.8f);
    }

    public static Vector2 DrawMoneyRequest(CanvasItem ci, Vector2 at, string name, string ship, int amount)
    {
        string credits = Investments.Credits(amount);
        string a = "AEIOU".Contains(ship[0]) ? "an" : "a";
        HudDraw.Text(ci, at, $"{name} is {credits} short for {a} {ship}", DesignTokens.Warn, HudDraw.NameSize);
        at.Y += Step;
        DrawKeys(ci, at, ("accept_order", $"give {credits}"), ("drop_order", "not now"));
        return at + new Vector2(0f, Step * 1.8f);
    }

    // The two keys with what they do; where the text after them goes.
    private static float DrawKeys(CanvasItem ci, Vector2 at, params (string Action, string Does)[] keys)
    {
        foreach (var (action, does) in keys)
        {
            if (InputBindings.KeyOf(action) is not { Length: > 0 } key)
                continue;
            at.X += UiDraw.KeyCap(ci, at - new Vector2(0f, 5f), key) + 7f;
            at.X += HudDraw.Text(ci, at, does, DesignTokens.TextHi, HudDraw.SmallSize) + 16f;
        }
        return at.X;
    }
}
