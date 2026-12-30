using System;
using Godot;

namespace StellarAllegiance.Ui;

// What is behind a full-screen menu when there is no scene to show: the dark background and a few still stars.
public sealed partial class MenuBackdrop : Control
{
    private const float PixelsPerStar = 32_000f;

    public MenuBackdrop()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    public override void _Notification(int what)
    {
        if (what == NotificationResized)
            QueueRedraw();
    }

    public override void _Draw()
    {
        DrawRect(new Rect2(Vector2.Zero, Size), DesignTokens.Void);
        var random = new Random(7);
        int stars = (int)(Size.X * Size.Y / PixelsPerStar);
        for (int i = 0; i < stars; i++)
        {
            var at = new Vector2(random.NextSingle() * Size.X, random.NextSingle() * Size.Y);
            float light = random.NextSingle();
            DrawCircle(
                at,
                0.6f + 0.9f * light,
                DesignTokens.TextIdle with
                {
                    A = 0.06f + 0.18f * light * light,
                },
                true,
                -1f,
                true
            );
        }
    }
}
