using System;
using Godot;

namespace StellarAllegiance.Ui;

// ── SETTINGS ─────────────────────────────────────────────────────────────────
// One setting per row: its name and a note at the left, the control at the right. A change counts at once, and the row
// remembers what it was before, so that Cancel can put it back. With the keyboard: up and down for the row, left and
// right for the value.
public abstract partial class SettingRow : MarginContainer
{
    private readonly Label _note;

    protected SettingRow(string title, string note)
    {
        FocusMode = FocusModeEnum.All;
        AddThemeConstantOverride("margin_left", ListRow.Side);
        AddThemeConstantOverride("margin_right", 4);
        AddThemeConstantOverride("margin_top", 5);
        AddThemeConstantOverride("margin_bottom", 5);
        CustomMinimumSize = new Vector2(0, 58);

        var text = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        text.AddThemeConstantOverride("separation", 0);
        text.AddChild(UiKit.MakeLabel(title));
        _note = UiKit.MakeLabel(note, UiKit.TextStyle.Label);
        _note.Visible = note.Length > 0;
        text.AddChild(_note);

        Line.AddThemeConstantOverride("separation", 16);
        Line.AddChild(text);
        AddChild(Line);
        FocusEntered += QueueRedraw;
        FocusExited += QueueRedraw;
    }

    protected HBoxContainer Line { get; } = new();

    public void SetNote(string note, bool warn = false)
    {
        _note.Text = note;
        _note.Visible = note.Length > 0;
        _note.AddThemeColorOverride("font_color", warn ? DesignTokens.Warn : DesignTokens.Text2);
    }

    // Back to what it was when the settings opened.
    public abstract void Revert();

    // To what it is out of the box.
    public abstract void Restore();

    // Show the setting as it is now, after something else changed it.
    public abstract void Sync();

    protected abstract void Nudge(int direction);

    public override void _GuiInput(InputEvent @event)
    {
        int direction =
            @event.IsActionPressed("ui_left", allowEcho: true) ? -1
            : @event.IsActionPressed("ui_right", allowEcho: true) ? 1
            : 0;
        if (direction == 0)
            return;
        Nudge(direction);
        AcceptEvent();
    }

    public override void _Draw() => UiDraw.Row(this, new Rect2(Vector2.Zero, Size), selected: false, hover: HasFocus(true));
}

// One of a few values.
public sealed partial class StepRow : SettingRow
{
    private readonly Choice _choice;
    private readonly Func<int> _get;
    private readonly Action<int> _set;
    private readonly int _before;
    private readonly int _standard;

    public StepRow(string title, string note, string[] options, Func<int> get, Action<int> set, int standard)
        : base(title, note)
    {
        (_get, _set, _standard) = (get, set, standard);
        _before = get();
        _choice = Choice.Create(options, _before, set);
        Sync();
        Line.AddChild(_choice);
    }

    public static StepRow Toggle(string title, string note, Func<bool> get, Action<bool> set, bool standard) =>
        new(title, note, ["Off", "On"], () => get() ? 1 : 0, i => set(i == 1), standard ? 1 : 0);

    // Only where it changed: going into and out of fullscreen is slow and visible, and the window may have changed by
    // itself since.
    public override void Revert()
    {
        if (_get() != _before)
            _set(_before);
    }

    public override void Restore() => _choice.Select(_standard);

    public override void Sync() => _choice.Show(_get());

    protected override void Nudge(int direction) => _choice.Step(direction);
}

// A value on a scale.
public sealed partial class RangeRow : SettingRow
{
    private readonly HSlider _slider;
    private readonly Label _value;
    private readonly Func<float> _get;
    private readonly Func<float, string> _format;
    private readonly Action<float> _set;
    private readonly float _before;
    private readonly float _standard;

    public RangeRow(
        string title,
        string note,
        (float From, float To, float Step) scale,
        Func<float> get,
        Action<float> set,
        float standard,
        Func<float, string> format
    )
        : base(title, note)
    {
        (_get, _set, _format, _standard, _before) = (get, set, format, standard, get());
        _slider = new HSlider
        {
            MinValue = scale.From,
            MaxValue = scale.To,
            Step = scale.Step,
            Value = _before,
            CustomMinimumSize = new Vector2(206, 44),
            FocusMode = FocusModeEnum.None,
        };
        _value = UiKit.MakeLabel(format(_before));
        _value.AddThemeFontOverride("font", UiFonts.Medium);
        _value.CustomMinimumSize = new Vector2(48, 0);
        _value.HorizontalAlignment = HorizontalAlignment.Right;
        _slider.ValueChanged += v =>
        {
            _value.Text = format((float)v);
            set((float)v);
        };
        Line.AddChild(_slider);
        Line.AddChild(_value);
    }

    public override void Revert()
    {
        if (!Mathf.IsEqualApprox((float)_slider.Value, _before))
            _set(_before);
    }

    public override void Restore() => _slider.Value = _standard;

    public override void Sync()
    {
        _slider.SetValueNoSignal(_get());
        _value.Text = _format((float)_slider.Value);
    }

    protected override void Nudge(int direction) => _slider.Value += direction * _slider.Step;
}
