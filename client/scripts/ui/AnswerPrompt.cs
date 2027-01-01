using System;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Ui;

// ── THE PROMPTS AT THE TOP LEFT ──────────────────────────────────────────────
// (in the hangar further down the left edge, as the sector map is in that corner)
// What waits for a yes or no: the vote on our side, then the order we were just given. Both are answered with the same
// two keys, and the vote goes first because its time runs out. An order we accepted stays there until it is done.
// The Hud puts it over every screen, since a vote also concerns the pilots in the hangar.
public sealed partial class AnswerPrompt : Control
{
    private const float Step = 19f;

    private GameNetClient _net = null!;
    private TargetMarkers _markers = null!;
    private const double HoldSec = 0.7;
    private bool _voting;
    private double _hold;
    private ushort _heard; // the last order that sounded

    // Whether there is something up there, for the shading behind it.
    public bool Shown { get; private set; }

    public void Init(GameNetClient net, TargetMarkers markers)
    {
        (_net, _markers) = (net, markers);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        UiFonts.EnsureLoaded();
    }

    public override void _Process(double delta)
    {
        // The keys of a vote that is over must not answer the order behind it.
        bool voting = _net.Link.Ballot is { Vote.Voted: false };
        _hold = _voting && !voting ? HoldSec : Math.Max(0, _hold - delta);
        _voting = voting;

        if (_net.Link.Order is null)
            _heard = 0; // another server counts from 1 again
        else if (_net.Link.Order is { } order && order.OrderId != _heard)
        {
            _heard = order.OrderId;
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.OrderReceived);
        }
        if (!Chat.Capturing && !InputGate.Typing(this) && !SettingsDialog.Active && !EscapeMenu.Active)
        {
            if (Input.IsActionJustPressed(InputNames.AnswerYes))
                Answer(true);
            else if (Input.IsActionJustPressed(InputNames.AnswerNo))
                Answer(false);
        }
        QueueRedraw();
    }

    private void Answer(bool yes)
    {
        if (_net.Link.Ballot is { Vote.Voted: false })
            _net.Vote(yes);
        else if (_hold <= 0 && _markers.OrderLine() is not null)
            _net.AnswerOrder(yes);
        else
            return;
        SfxManager.Instance?.PlayUi(yes ? SfxManager.SfxId.UiClick : SfxManager.SfxId.MenuClose);
    }

    public override void _Draw()
    {
        bool docked = ShipLoadout.Active && !SectorOverview.Active;
        var at = docked ? new Vector2(30f, Size.Y * 0.57f) : new Vector2(HudLayout.Side, HudLayout.Top + 22f);
        Shown = false;
        if (MatchFinale.Active || Lobby.Active)
            return;
        bool voting = false;
        if (_net.Link.Ballot is var (vote, left))
        {
            voting = !vote.Voted;
            Back(3);
            at = DrawVote(this, at, vote, left);
            Shown = true;
        }
        if (_markers.OrderLine() is not { } order || _net.Link.Order is not { } given)
            return;
        Back(4);
        DrawOrder(this, at, given.From ?? "", order.Text, order.Where, _net.Link.OrderAccepted, keys: !voting);
        Shown = true;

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

    // Both return where the next thing below goes.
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
            float x = DrawKeys(ci, at, "yes", "no");
            HudDraw.Text(ci, new Vector2(x, at.Y), tally, DesignTokens.Text2, HudDraw.SmallSize);
        }
        return at + new Vector2(0f, Step * 1.8f);
    }

    public static Vector2 DrawOrder(
        CanvasItem ci,
        Vector2 at,
        string from,
        string text,
        string where,
        bool accepted,
        bool keys = true
    )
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
        if (!accepted && keys)
            DrawKeys(ci, at, "accept", "decline");
        return at + new Vector2(0f, Step * 1.8f);
    }

    // The two keys with what they do; where the text after them goes.
    private static float DrawKeys(CanvasItem ci, Vector2 at, string yes, string no)
    {
        foreach (var (action, does) in new[] { ("answer_yes", yes), ("answer_no", no) })
        {
            if (InputBindings.KeyOf(action) is not { Length: > 0 } key)
                continue;
            at.X += UiDraw.KeyCap(ci, at - new Vector2(0f, 5f), key) + 7f;
            at.X += HudDraw.Text(ci, at, does, DesignTokens.TextHi, HudDraw.SmallSize) + 16f;
        }
        return at.X;
    }
}
