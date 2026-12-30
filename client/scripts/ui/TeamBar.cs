using Godot;

namespace StellarAllegiance.Ui;

// One figure of both sides: ours and theirs left and right of what it is, over a line shared out between them. With a
// goal, a mark stands where a side has won.
public sealed partial class TeamBar : Control
{
    private readonly string _title;
    private readonly bool _large;
    private (string Text, float Value) _a = ("0", 0f),
        _b = ("0", 0f);
    private float _goal; // share of the whole that wins; 0 = none

    public TeamBar(string title, bool large = false)
    {
        (_title, _large) = (title, large);
        CustomMinimumSize = new Vector2(0, large ? 54 : 44);
        MouseFilter = MouseFilterEnum.Ignore;
    }

    public void Set(int a, int b) => Set((a.ToString(), a), (b.ToString(), b));

    public void Set((string Text, float Value) a, (string Text, float Value) b, float goal = 0f)
    {
        if (a == _a && b == _b && goal == _goal)
            return;
        (_a, _b, _goal) = (a, b, goal);
        QueueRedraw();
    }

    public override void _Draw()
    {
        float text = Size.Y - 14f;
        int size = _large ? DesignTokens.HeroSize : DesignTokens.TitleSize;
        HudDraw.Text(this, new Vector2(0f, text), _a.Text, DesignTokens.FactionText0, size);
        HudDraw.Text(this, new Vector2(Size.X, text), _b.Text, DesignTokens.FactionText1, size, HorizontalAlignment.Right);
        HudDraw.Text(
            this,
            new Vector2(Size.X * 0.5f, text),
            _title,
            DesignTokens.Text2,
            DesignTokens.LabelSize,
            HorizontalAlignment.Center
        );

        // A pilot's penalties can push a side below zero.
        float a = Mathf.Max(0f, _a.Value);
        float b = Mathf.Max(0f, _b.Value);
        float split = Size.X * (a + b > 0f ? a / (a + b) : 0.5f);
        const float gap = 4f;
        float line = Size.Y - 5f;
        bool any = a + b > 0f;
        DrawRect(
            new Rect2(0f, line, Mathf.Max(0f, split - gap * 0.5f), 3f),
            any ? DesignTokens.Faction0 : DesignTokens.GaugeTrack
        );
        DrawRect(
            new Rect2(split + gap * 0.5f, line, Mathf.Max(0f, Size.X - split - gap * 0.5f), 3f),
            any ? DesignTokens.Faction1 : DesignTokens.GaugeTrack
        );
        if (_goal <= 0f)
            return;
        foreach (float at in new[] { _goal, 1f - _goal })
            DrawRect(new Rect2(Size.X * at - 1f, line - 4f, 2f, 11f), DesignTokens.TextHi);
    }
}
