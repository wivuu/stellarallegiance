using System;
using Godot;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// The pilot picked in the list, when it isn't us.
public sealed record PickedPilot(int Id, string Name, bool Muted, bool OnOurSide, byte Wing);

// What TeamTools shows, as of now.
public sealed record TeamToolsInfo(
    PickedPilot? Picked,
    bool Commander, // us
    byte Wing, // ours
    int Balance,
    bool Donates,
    bool MayKeep,
    bool MayMutiny,
    bool MayResign
);

public interface ITeamToolActions
{
    void Whisper(PickedPilot pilot);
    void SetMuted(string name, bool muted);
    void SetWing(int? pilot, byte wing); // null = ourselves
    void Give(int? pilot, int amount); // null = the team
    void AskForMoney(int amount);
    void SetDonates(bool on);
    void Propose(bool resign);
}

// ── UNDER THE LIST OF PILOTS ─────────────────────────────────────────────────
// What a pilot can do about their side: talk to the one picked in the list, choose a wing, deal with their own money,
// and call a vote. Only shows and asks (TeamPanel).
public sealed partial class TeamTools : VBoxContainer
{
    private const int Small = 100,
        Large = 500;
    private const double SureSeconds = 3.0;

    private readonly ITeamToolActions _actions;
    private TeamToolsInfo? _shown;
    private FlatButton? _resign;
    private double _sure; // seconds the button to resign still asks

    public TeamTools() => _actions = null!;

    public TeamTools(ITeamToolActions actions)
    {
        _actions = actions;
        AddThemeConstantOverride("separation", 2);
    }

    public void Show(TeamToolsInfo info)
    {
        if (info == _shown)
            return;
        _shown = info;
        _sure = 0; // the new button asks from the start
        _resign = null;
        foreach (Node child in GetChildren())
        {
            RemoveChild(child);
            child.QueueFree();
        }
        var picked = info.Picked;
        var mate = picked is { OnOurSide: true } ? picked : null;

        var talk = Line(picked?.Name ?? "Nobody picked");
        if (picked is null)
            talk.AddChild(Text("Click a pilot to whisper to them, or to give them credits."));
        else
        {
            Add(talk, "Whisper", () => _actions.Whisper(picked));
            Add(talk, picked.Muted ? "Unmute" : "Mute", () => _actions.SetMuted(picked.Name, !picked.Muted));
        }

        var theirs = info.Commander ? mate : null; // the commander sorts the others too
        var wings = Line(theirs is null ? "Your wing" : $"Wing of {theirs.Name}");
        byte now = theirs?.Wing ?? info.Wing;
        Add(wings, "None", () => _actions.SetWing(theirs?.Id, Wings.None), now == Wings.None);
        for (byte i = 0; i < Wings.Names.Length; i++)
        {
            byte wing = i;
            Add(wings, Wings.Names[i], () => _actions.SetWing(theirs?.Id, wing), now == wing);
        }

        var pay = Line("Your pay");
        if (info.MayKeep)
        {
            Add(pay, "To the team", () => _actions.SetDonates(true), info.Donates);
            Add(pay, "Keep it", () => _actions.SetDonates(false), !info.Donates);
        }
        else
            pay.AddChild(Text("It always goes to the team."));
        Add(pay, $"Ask for {Large}", () => _actions.AskForMoney(Large));

        if (info.Balance > 0)
        {
            var money = Line($"Your {Investments.Credits(info.Balance)} credits");
            money.AddChild(Text($"Give {mate?.Name ?? "the team"}"));
            foreach (int amount in new[] { Small, Large })
                if (amount < info.Balance)
                    Add(money, $"{amount}", () => _actions.Give(mate?.Id, amount));
            Add(money, "All of it", () => _actions.Give(mate?.Id, info.Balance));
        }

        if (!info.MayMutiny && !info.MayResign)
            return;
        var vote = Line("Call a vote");
        if (info.MayMutiny)
            Add(vote, "Make me the commander", () => _actions.Propose(resign: false));
        if (info.MayResign)
            _resign = Add(vote, "Give up the match", Resign, variant: ButtonVariant.Danger);
    }

    // Alone on a side it is over at once, so it asks again.
    private void Resign()
    {
        if (_sure <= 0)
        {
            _sure = SureSeconds;
            _resign!.Text = "Really give up? Press again";
            return;
        }
        _sure = 0;
        _resign!.Text = "Give up the match";
        _actions.Propose(resign: true);
    }

    public override void _Process(double delta)
    {
        if (_sure <= 0)
            return;
        _sure -= delta;
        if (_sure <= 0 && _resign is not null)
            _resign.Text = "Give up the match";
    }

    private HFlowContainer Line(string title)
    {
        var line = new HFlowContainer();
        line.AddThemeConstantOverride("h_separation", 0);
        line.AddThemeConstantOverride("v_separation", 0);
        var name = UiKit.MakeLabel(title, UiKit.TextStyle.Label);
        name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        name.CustomMinimumSize = new Vector2(150, 30);
        name.VerticalAlignment = VerticalAlignment.Center;
        line.AddChild(name);
        AddChild(line);
        return line;
    }

    private static Label Text(string text)
    {
        var label = UiKit.MakeLabel(text, UiKit.TextStyle.Label, DesignTokens.TextDim);
        label.CustomMinimumSize = new Vector2(0, 30);
        label.VerticalAlignment = VerticalAlignment.Center;
        return label;
    }

    private static FlatButton Add(
        Control line,
        string text,
        Action pressed,
        bool selected = false,
        ButtonVariant variant = ButtonVariant.Secondary
    )
    {
        var button = UiKit.MakeButton(text, pressed, variant);
        button.TextSize = DesignTokens.LabelSize;
        button.CustomMinimumSize = new Vector2(0, 30);
        button.FocusMode = FocusModeEnum.None; // Enter opens the chat
        button.Selected = selected;
        line.AddChild(button);
        return button;
    }
}
