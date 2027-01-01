using System;
using System.Collections.Generic;
using Godot;

namespace StellarAllegiance.Ui;

// The ways to go on with a slash command, listed at the field it is typed in. Tab takes the marked one, Up and Down mark
// another, a click takes it too. Enter sends the line as it stands, unless one was marked by hand.
public partial class ChatSuggestions : Control
{
    private const float Row = 20f;
    private const float Pad = 8f;
    private const float Gap = 18f; // between a command and what it does

    private readonly LineEdit _field;
    private readonly Func<string, IReadOnlyList<ChatSuggestion>> _suggest;
    private readonly bool _above;
    private IReadOnlyList<ChatSuggestion> _rows = [];
    private int _at;
    private bool _marked; // by the arrow keys
    private float _labels; // the widest one

    // The line was filled in from the list.
    public event Action? Taken;

    public ChatSuggestions(LineEdit field, Func<string, IReadOnlyList<ChatSuggestion>> suggest, bool above)
    {
        (_field, _suggest, _above) = (field, suggest, above);
        TopLevel = true; // it lies over its neighbours, and no container places it
        ZIndex = 1;
        Visible = false;
        FocusMode = FocusModeEnum.None;
        MouseFilter = MouseFilterEnum.Stop;
        _field.TextChanged += _ => Refresh();
    }

    // To be called when the line changes in another way than by typing.
    public void Refresh()
    {
        _rows = _suggest(_field.Text);
        (_at, _marked, _labels) = (0, false, 0f);
        float whats = 0f;
        foreach (var row in _rows)
        {
            _labels = Mathf.Max(_labels, HudDraw.Width(row.Label));
            whats = Mathf.Max(whats, HudDraw.Width(row.What));
        }
        Size = new Vector2(_labels + Gap + whats + 2f * Pad, _rows.Count * Row + Pad);
        Place();
        QueueRedraw();
    }

    // True when the key was for the list.
    public bool HandleKey(Key key)
    {
        if (_rows.Count == 0)
            return key == Key.Tab && _field.Text.StartsWith('/'); // nothing to fill in, and no other meaning here
        switch (key)
        {
            case Key.Up or Key.Down:
                _at = Mathf.PosMod(_at + (key == Key.Down ? 1 : -1), _rows.Count);
                _marked = true;
                QueueRedraw();
                return true;
            case Key.Tab:
            case Key.Enter or Key.KpEnter when _marked:
                Take(_at);
                return true;
            default:
                return false;
        }
    }

    private void Take(int row)
    {
        _field.Text = _rows[row].Fill;
        _field.CaretColumn = _field.Text.Length;
        Refresh();
        Taken?.Invoke();
    }

    public override void _Process(double delta) => Place();

    private void Place()
    {
        Visible = _rows.Count > 0 && _field.IsVisibleInTree() && _field.HasFocus();
        var field = _field.GetGlobalRect();
        Position = new Vector2(field.Position.X, _above ? field.Position.Y - Size.Y - 4f : field.End.Y + 4f);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is not InputEventMouse mouse)
            return;
        int row = (int)((mouse.Position.Y - Pad * 0.5f) / Row);
        if (row < 0 || row >= _rows.Count)
            return;
        if (row != _at)
        {
            _at = row;
            QueueRedraw();
        }
        if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
            Take(row);
        AcceptEvent();
    }

    public override void _Draw()
    {
        DrawRect(new Rect2(Vector2.Zero, Size), DesignTokens.PanelDeep);
        for (int i = 0; i < _rows.Count; i++)
        {
            float top = Pad * 0.5f + i * Row;
            if (i == _at)
                DrawRect(new Rect2(0f, top, Size.X, Row), DesignTokens.Selected);
            HudDraw.Text(this, new Vector2(Pad, top + 14.5f), _rows[i].Label, DesignTokens.TextHi);
            HudDraw.Text(this, new Vector2(Pad + _labels + Gap, top + 14.5f), _rows[i].What, DesignTokens.Text2);
        }
    }
}
