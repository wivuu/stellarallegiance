using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace StellarAllegiance.Ui;

// ── BUILDING AND RESEARCH ────────────────────────────────────────────────────
// The list of what a side can invest in, and all about the picked one: what it costs, needs and opens, and the button to
// order it. The same in the hangar and in the panel over the flight view, where it is narrower and the details stand left of
// the list. It shows what the read function gives it, four times a second.
public sealed partial class InvestmentView : HBoxContainer
{
    private const double ReadEvery = 0.25;
    private const double AnswerWithin = 3.0; // seconds the server has before the button comes back

    // Whether to show what is locked and what is finished; for building and for research, as long as the game runs.
    // Both start without the locked ones: what the side can't have yet only gets in the way.
    private static readonly bool[] ShowLocked = [false, false];
    private static readonly bool[] ShowDone = [true, true];

    private readonly Func<IReadOnlyList<InvestmentTab>> _read;
    private readonly bool _narrow;

    private readonly VBoxContainer _tabs = new();
    private readonly VBoxContainer _about = new();
    private readonly VBoxContainer _list = new();
    private readonly InvestmentPicture _picture;
    private readonly Label _kind = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private readonly Label _name = UiKit.MakeLabel("", UiKit.TextStyle.Title);
    private readonly Label _cost = UiKit.MakeLabel("");
    private readonly Label _description = Wrapped(UiKit.TextStyle.Label, DesignTokens.TextHi);
    private readonly VBoxContainer _needs = new();
    private readonly Label _unlocks = Wrapped(UiKit.TextStyle.Label);
    private readonly Label _note = Wrapped(UiKit.TextStyle.Label);
    private readonly Label _nothing = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private FlatButton _order = null!;
    private FlatButton _cancel = null!;
    private CheckBox _locked = null!;
    private CheckBox _done = null!;

    private IReadOnlyList<InvestmentTab> _all = [];
    private readonly Dictionary<string, string> _pickedIn = []; // the picked one of each tab
    private string _tab = "";
    private double _wait;
    private (string Id, string Status, double Until)? _sent; // ordered, not answered yet
    private string _aboutKey = "";

    public InvestmentView(Func<IReadOnlyList<InvestmentTab>> read, bool narrow)
    {
        (_read, _narrow) = (read, narrow);
        _picture = new InvestmentPicture(narrow ? new Vector2(150, 84) : new Vector2(260, 150), narrow ? 44f : 72f)
        {
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        };
    }

    // Godot makes an empty one of every node class now and then.
    public InvestmentView()
        : this(() => [], false) { }

    private int Kind => _tab == Investments.Construction ? 0 : 1;

    public override void _Ready()
    {
        SizeFlagsHorizontal = SizeFlagsVertical = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", _narrow ? 24 : 40);
        _order = Button(ButtonVariant.Primary, () => Picked?.Order);
        _order.PressSound = SfxManager.SfxId.UiInvest;
        _cancel = Button(ButtonVariant.Danger, () => Picked?.Cancel);
        _locked = UiKit.MakeCheckbox("Show locked", false, on => Filter(ShowLocked, on));
        _done = UiKit.MakeCheckbox("Show finished", false, on => Filter(ShowDone, on));
        _locked.FocusMode = _done.FocusMode = FocusModeEnum.None;
        _tabs.AddThemeConstantOverride("separation", 0);
        _list.AddThemeConstantOverride("separation", 0);
        _list.SizeFlagsHorizontal = _about.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _about.AddThemeConstantOverride("separation", 10);
        var title = new VBoxContainer();
        title.AddThemeConstantOverride("separation", 0);
        title.AddChild(_kind);
        title.AddChild(_name);
        foreach (var part in new Control[] { _picture, title, _cost, _description, _needs, _unlocks })
            _about.AddChild(part);
        _name.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        var left = new VBoxContainer { CustomMinimumSize = new Vector2(_narrow ? 210 : 200, 0) };
        left.AddThemeConstantOverride("separation", 10);
        left.AddChild(_tabs);
        AddChild(left);
        var list = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        list.AddThemeConstantOverride("separation", 10);
        list.AddChild(Scroll(_list));
        var filters = new HBoxContainer();
        filters.AddThemeConstantOverride("separation", 24);
        filters.AddChild(_locked);
        filters.AddChild(_done);
        list.AddChild(filters);
        AddChild(list);
        VBoxContainer details = left;
        if (_narrow)
            left.AddChild(new LineDivider());
        else
        {
            details = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
            details.AddThemeConstantOverride("separation", 10);
            AddChild(details);
        }
        details.AddChild(Scroll(_about));
        foreach (var part in new Control[] { _note, _order, _cancel })
            details.AddChild(part);
        Refresh();

        static ScrollContainer Scroll(Control content)
        {
            var scroll = new ScrollContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ExpandFill,
                HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            };
            scroll.AddChild(content);
            return scroll;
        }
    }

    private static Label Wrapped(UiKit.TextStyle style, Color? color = null)
    {
        var label = UiKit.MakeLabel("", style, color);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        return label;
    }

    private FlatButton Button(ButtonVariant variant, Func<(string Text, Action Do)?> action)
    {
        var button = UiKit.MakeButton("", Press, variant);
        button.FocusMode = FocusModeEnum.None; // the space bar and Enter fly the ship and open the chat
        button.CustomMinimumSize = new Vector2(0, 44);
        return button;

        void Press()
        {
            if (action() is not { } act || Picked is not { } item)
                return;
            act.Do();
            _sent = (item.Id, item.Status, Time.GetTicksMsec() / 1000.0 + AnswerWithin);
            Refresh();
        }
    }

    private void Filter(bool[] filter, bool on)
    {
        if (filter[Kind] == on)
            return;
        filter[Kind] = on;
        Refresh();
    }

    // The page to be on, when the caller knows better than the last pick.
    public void Show(string tab)
    {
        if (_tab == tab || _all.All(t => t.Name != tab))
            return;
        _tab = tab;
        Refresh();
    }

    private Investment? Picked => Items.FirstOrDefault(i => i.Id == _pickedIn.GetValueOrDefault(_tab));

    private IEnumerable<Investment> Items =>
        (_all.FirstOrDefault(t => t.Name == _tab)?.Items ?? []).Where(i =>
            (i.State != InvestmentState.Locked || ShowLocked[Kind]) && (i.State != InvestmentState.Done || ShowDone[Kind])
        );

    public override void _Process(double delta)
    {
        if ((_wait -= delta) <= 0 && IsVisibleInTree())
            Refresh();
    }

    private void Refresh()
    {
        _wait = ReadEvery;
        if (!IsNodeReady() && _order == null)
            return;
        _all = _read();
        if (_all.All(t => t.Name != _tab))
            _tab = _all.Count > 0 ? _all[0].Name : "";
        RefreshTabs();
        _locked.SetPressedNoSignal(ShowLocked[Kind]);
        _done.SetPressedNoSignal(ShowDone[Kind]);

        var items = Items.ToList();
        if (Picked == null && items.Count > 0)
            _pickedIn[_tab] = (items.FirstOrDefault(i => i.State == InvestmentState.Open) ?? items[0]).Id;
        RefreshList(items);
        RefreshAbout();
    }

    private void RefreshTabs()
    {
        _tabs.Visible = _all.Count > 1;
        if (!_narrow)
            _tabs.GetParent<Control>().Visible = _tabs.Visible;
        // By name: one kind of base can go as another comes.
        if (!_tabs.GetChildren().OfType<FlatButton>().Select(b => b.Text).SequenceEqual(_all.Select(t => t.Name)))
        {
            Clear(_tabs);
            foreach (var tab in _all)
            {
                string name = tab.Name;
                var button = UiKit.MakeButton(name, () =>
                {
                    _tab = name;
                    Refresh();
                });
                button.FocusMode = FocusModeEnum.None;
                button.Alignment = HorizontalAlignment.Left;
                button.CustomMinimumSize = new Vector2(0, _narrow ? 29 : 40);
                _tabs.AddChild(button);
            }
        }
        foreach (var button in _tabs.GetChildren().OfType<FlatButton>())
            button.Selected = button.Text == _tab;
    }

    // The rows stay as long as the list has the same entries, so that a hover or a click doesn't get lost.
    private void RefreshList(List<Investment> items)
    {
        var rows = _list.GetChildren().OfType<InvestmentRow>().ToList();
        if (!rows.Select(r => r.Item.Id).SequenceEqual(items.Select(i => i.Id)))
        {
            Clear(_list);
            rows.Clear();
            bool headings = items.Select(i => i.Group).Distinct().Count() > 1;
            for (int i = 0; i < items.Count; i++)
            {
                if (headings && (i == 0 || items[i].Group != items[i - 1].Group))
                {
                    var heading = new MarginContainer();
                    heading.AddThemeConstantOverride("margin_left", ListRow.Side);
                    heading.AddThemeConstantOverride("margin_top", i == 0 ? 0 : 16);
                    heading.AddChild(UiKit.MakeLabel(items[i].Group, UiKit.TextStyle.Label));
                    _list.AddChild(heading);
                }
                var row = new InvestmentRow(items[i]);
                row.Picked += () =>
                {
                    _pickedIn[_tab] = row.Item.Id;
                    Refresh();
                };
                _list.AddChild(row);
                rows.Add(row);
            }
            _nothing.Text = _all.Count == 0 ? "Waiting for the server." : "Nothing to show with these filters.";
            if (items.Count == 0)
                _list.AddChild(_nothing);
        }
        for (int i = 0; i < rows.Count; i++)
        {
            rows[i].Set(items[i]);
            rows[i].Selected = items[i].Id == _pickedIn.GetValueOrDefault(_tab);
        }
    }

    private void RefreshAbout()
    {
        var item = Picked;
        _about.Visible = _note.Visible = item != null;
        if (item == null)
        {
            _order.Visible = _cancel.Visible = false;
            _aboutKey = "";
            return;
        }
        if (
            _sent is { } sent
            && (sent.Id != item.Id || sent.Status != item.Status || sent.Until < Time.GetTicksMsec() / 1000.0)
        )
            _sent = null;

        _order.Visible = item.Order != null;
        _order.Text = _sent != null ? "Sending" : item.Order?.Text ?? "";
        _cancel.Visible = item.Cancel != null;
        _cancel.Text = _sent != null ? "Sending" : item.Cancel?.Text ?? "";
        _order.Disabled = _cancel.Disabled = _sent != null;
        _note.Text = item.Note;

        // The rest only changes with the pick and with what the side has.
        string key = item.Id + item.Look + string.Concat(item.Needs.Select(n => n.Met ? '1' : '0'));
        if (key == _aboutKey)
            return;
        _aboutKey = key;
        _picture.Set(item.Look);
        _picture.Visible = item.Look != null;
        _kind.Text = item.Look?.Kind ?? "";
        _kind.Visible = _kind.Text.Length > 0;
        _name.Text = item.Name;
        _cost.Text =
            item.Price is not { } price ? ""
            : item.Seconds > 0 ? $"{Investments.Credits(price)} credits,  {Investments.Clock(item.Seconds)}"
            : $"{Investments.Credits(price)} credits";
        _cost.Visible = item.Price != null;
        _description.Text = item.Description;
        _description.Visible = item.Description.Length > 0;
        Clear(_needs);
        foreach (var (name, met) in item.Needs)
            _needs.AddChild(
                UiKit.MakeLabel(met ? $"Has {name}" : $"Needs {name}", UiKit.TextStyle.Label, met ? null : DesignTokens.Warn)
            );
        _needs.Visible = item.Needs.Count > 0;
        string opens = string.Join(", ", item.Unlocks?.Invoke() ?? []);
        _unlocks.Text = $"Gives you {opens}";
        _unlocks.Visible = opens.Length > 0;
    }

    // Out of the tree at once: a freed child would still count this frame.
    private void Clear(Node parent)
    {
        foreach (Node child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            if (child != _nothing)
                child.QueueFree();
        }
    }

    // For the harness that clicks through the hangar: the middle of the first row that can be ordered, and of the button.
    public Vector2? FirstOpen =>
        _list
            .GetChildren()
            .OfType<InvestmentRow>()
            .FirstOrDefault(r => r.Item.State == InvestmentState.Open)
            ?.GetGlobalRect()
            .GetCenter();

    public Vector2? OrderButton => _order.Visible ? _order.GetGlobalRect().GetCenter() : null;

    public override void _ExitTree()
    {
        if (_nothing.GetParent() == null)
            _nothing.QueueFree();
    }
}

// One line of the list: its picture, the name and the price, how far it is or what kind of thing it is, and a thin line that
// fills while it runs.
public sealed partial class InvestmentRow : ListRow
{
    private const float Indent = 18f;
    private static readonly Vector2 PictureSize = new(62, 40);

    private readonly InvestmentPicture _picture = new(PictureSize, 26f)
    {
        SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        SizeFlagsVertical = SizeFlags.ShrinkCenter,
    };

    public Investment Item { get; private set; }

    public InvestmentRow(Investment item)
    {
        Item = item;
        TakesFocus = false;
        CustomMinimumSize = new Vector2(0, 52);
        AddChild(_picture);
        _picture.Set(item.Look, Faint);
    }

    // Godot makes an empty one of every node class now and then.
    public InvestmentRow()
        : this(new Investment("", "", InvestmentState.Open, "")) { }

    private bool Faint => Item.State is InvestmentState.Locked or InvestmentState.Done;

    public void Set(Investment item)
    {
        // Not the whole record: it carries fresh actions every time.
        bool same =
            (item.Name, item.Status, item.State, item.Price, item.Progress, item.Depth)
            == (Item.Name, Item.Status, Item.State, Item.Price, Item.Progress, Item.Depth);
        Item = item;
        _picture.Set(item.Look, Faint);
        if (!same)
            QueueRedraw();
    }

    public override void _Draw()
    {
        base._Draw();
        bool faint = Faint;
        string below = Item.Status.Length > 0 ? Item.Status : Item.Look?.Kind ?? "";
        float x = Side + PictureSize.X + 12f + Item.Depth * Indent;
        float line = below.Length > 0 ? 17f : Size.Y * 0.5f;
        float right = Size.X - Side;
        UiDraw.TextMiddle(
            this,
            new Vector2(x, line),
            Item.Name,
            faint ? DesignTokens.Text2 : DesignTokens.TextHi,
            DesignTokens.NameSize
        );
        if (Item.Price is { } price && Item.State != InvestmentState.Done)
        {
            string text = Investments.Credits(price);
            float width = HudDraw.Width(text, DesignTokens.DataSize);
            UiDraw.TextMiddle(
                this,
                new Vector2(right - width, line),
                text,
                faint ? DesignTokens.Text2 : DesignTokens.TextHi,
                DesignTokens.DataSize
            );
        }
        UiDraw.TextMiddle(this, new Vector2(x, 37f), below, DesignTokens.Text2, DesignTokens.LabelSize);
        if (Item.Progress is { } progress)
        {
            DrawRect(new Rect2(x, Size.Y - 4f, right - x, 2f), DesignTokens.BorderHi);
            DrawRect(new Rect2(x, Size.Y - 4f, (right - x) * Mathf.Clamp(progress, 0f, 1f), 2f), DesignTokens.Accent);
        }
    }
}
