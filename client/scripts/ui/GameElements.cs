using System;
using Godot;

namespace StellarAllegiance.Ui;

// ── 06 GAME ELEMENTS ─────────────────────────────────────────────────────────

// A slot of the ship and the part in it: the part's name, below it the slot and what the part does. Optionally
// interactive (the hangar's hardpoint rows): set Accent/Selected and listen to Pressed.
public partial class LoadoutSlot : PanelContainer
{
    private Label _slot = null!;
    private Label _name = null!;
    private Label _stats = null!;
    private PartPicture? _picture;

    public Color Accent = DesignTokens.Accent;

    // Left-click anywhere on the card. Only meaningful when a handler is attached; the
    // static showcase cards simply never connect it.
    public event Action? Pressed;

    private bool _selected;
    public bool Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            if (_name != null)
                Restyle();
        }
    }

    public override void _Ready() => EnsureBuilt();

    private void EnsureBuilt()
    {
        if (_name != null)
            return;
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 1);
        _slot = UiKit.MakeLabel("", UiKit.TextStyle.Caption);
        _name = UiKit.MakeLabel("", UiKit.TextStyle.Name);
        _stats = UiKit.MakeLabel("", UiKit.TextStyle.Caption);
        col.AddChild(_name);
        col.AddChild(_slot);
        col.AddChild(_stats);
        AddChild(col);
        Restyle();
    }

    private void Restyle()
    {
        var sb = new StyleBoxFlat
        {
            BgColor = _selected ? DesignTokens.Selected : Colors.Transparent,
            BorderColor = DesignTokens.BorderLo,
            AntiAliasing = false,
        };
        sb.BorderWidthTop = 1;
        sb.ContentMarginLeft = sb.ContentMarginRight = 12;
        sb.ContentMarginTop = sb.ContentMarginBottom = 8;
        AddThemeStyleboxOverride("panel", sb);
        _slot.AddThemeColorOverride("font_color", Accent == DesignTokens.Accent ? DesignTokens.Text2 : Accent);
    }

    // `model` (a GLB path) puts a picture of the part at the card's right, behind the text so a long stat line
    // never widens the card.
    public void Configure(string slotLabel, string name, string stats, string? model = null)
    {
        EnsureBuilt();
        _picture?.QueueFree();
        _picture = null;
        if (model != null)
        {
            _picture = new PartPicture(model)
            {
                SizeFlagsHorizontal = SizeFlags.ShrinkEnd,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            AddChild(_picture);
            MoveChild(_picture, 0);
        }
        _slot.Text = slotLabel;
        _name.Text = name;
        _stats.Text = stats;
        _stats.Visible = !string.IsNullOrEmpty(stats);
        Restyle();
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true })
        {
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
            Pressed?.Invoke();
            AcceptEvent();
        }
    }
}
