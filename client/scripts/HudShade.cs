using Godot;
using StellarAllegiance.Ui;

// The flight HUD's only backdrop: soft dark gradients behind the corner texts, instead of panels. The two in the bottom
// corners always; the top and the one behind the target display fade in while there is something to read there.
public partial class HudShade : Control
{
    private const float FadePerSec = 4f;

    // Set by the Hud each frame.
    public bool TopShown;
    public bool MapShown; // the command map: behind its order bar and its panels at the left edge
    public Rect2? TargetRect;

    private float _top,
        _target;
    private bool _map;
    private Rect2 _targetRect; // kept while it fades out
    private GradientTexture2D _down = null!,
        _round = null!;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect); // with offsets: it draws by its own Size
        MouseFilter = MouseFilterEnum.Ignore;
        _down = Texture(GradientTexture2D.FillEnum.Linear, new Vector2(0f, 0f), new Vector2(0f, 1f), 4, 64);
        _round = Texture(GradientTexture2D.FillEnum.Radial, new Vector2(0.5f, 0.5f), new Vector2(1f, 0.5f), 128, 128);

        static GradientTexture2D Texture(GradientTexture2D.FillEnum fill, Vector2 from, Vector2 to, int width, int height) =>
            new()
            {
                Gradient = new Gradient
                {
                    Offsets = [0f, 0.35f, 1f],
                    Colors = [DesignTokens.Void, new Color(DesignTokens.Void, 0.62f), new Color(DesignTokens.Void, 0f)],
                },
                Fill = fill,
                FillFrom = from,
                FillTo = to,
                Width = width,
                Height = height,
            };
    }

    public override void _Process(double delta)
    {
        if (TargetRect is { } r)
            _targetRect = r;
        float top = Mathf.MoveToward(_top, TopShown ? 1f : 0f, (float)delta * FadePerSec);
        float target = Mathf.MoveToward(_target, TargetRect is null ? 0f : 1f, (float)delta * FadePerSec);
        if (top == _top && target == _target && TargetRect is null && _map == MapShown)
            return; // nothing moved: what was drawn last still stands
        _top = top;
        _map = MapShown;
        _target = target;
        QueueRedraw();
    }

    public override void _Draw()
    {
        // Wide rather than round, and centered on the corner, so only a quarter of each is on screen.
        Blob(new Vector2(0f, Size.Y), new Vector2(620f, 380f), 0.72f);
        Blob(Size, new Vector2(700f, 420f), 0.72f);
        if (_map)
        {
            Blob(new Vector2(Size.X * 0.5f, Size.Y), new Vector2(760f, 230f), 0.72f);
            Blob(new Vector2(0f, Size.Y * 0.4f), new Vector2(480f, 460f), 0.62f);
            Blob(new Vector2(Size.X, 0f), new Vector2(520f, 210f), 0.62f);
        }
        if (_top > 0f)
            DrawTextureRect(_down, new Rect2(0f, 0f, Size.X, 190f), false, new Color(1f, 1f, 1f, 0.5f * _top));
        if (_target > 0f)
            Blob(_targetRect.GetCenter() + new Vector2(0f, 20f), new Vector2(420f, 190f), 0.6f * _target);

        void Blob(Vector2 center, Vector2 radius, float alpha) =>
            DrawTextureRect(_round, new Rect2(center - radius, radius * 2f), false, new Color(1f, 1f, 1f, alpha));
    }
}
