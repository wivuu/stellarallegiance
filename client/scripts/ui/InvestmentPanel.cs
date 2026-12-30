using Godot;
using StellarAllegiance.Net;

namespace StellarAllegiance.Ui;

// Building and research while you fly.
public sealed partial class InvestmentPanel(WorldRenderer world, GameNetClient net, DefRegistry defs) : SidePanel
{
    private readonly Investments _investments = new(defs, world, net);
    private readonly Label _credits = UiKit.MakeLabel("", UiKit.TextStyle.Title);

    protected override bool AtLeft => false;
    protected override float Soft => 40f;

    // Up to the gauge ring.
    protected override float Wide =>
        Mathf.Clamp(Size.X * 0.5f - HudLayout.RingOuter * HudLayout.Fit(Size) - Edge - 30f, 540f, 660f);
    protected override float Bottom => 210f;
    protected override string OwnKey => InputNames.ScreenInvestment;

    protected override void Build()
    {
        AddHead("Investment").AddChild(_credits);
        Body.AddChild(new InvestmentView(() => _investments.Read(construction: true, research: true), narrow: true));
    }

    public override void _Process(double delta)
    {
        base._Process(delta);
        _credits.Text = $"{Investments.Credits(world.TeamState.Credits(world.LocalTeam ?? net.MyTeam))} credits";
    }
}
