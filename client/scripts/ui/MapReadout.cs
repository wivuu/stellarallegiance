using System.Collections.Generic;
using Godot;

namespace StellarAllegiance.Ui;

// The command map's left edge: our ship and our target as short lists of gauges, for the ring and the target display that
// make way for the map.
public sealed partial class MapReadout : Control
{
    public readonly record struct Gauge(string Name, float Value, string Text, Color Color, bool Blocks = false);

    public sealed record Panel(
        string Title,
        string Name,
        string Kind,
        Color Color,
        IReadOnlyList<Gauge> Gauges,
        IReadOnlyList<(string Name, string Text)> Facts
    );

    private const float RowStep = 21f;
    private const float BarAt = 78f;
    private const float BarWide = 120f;
    private const float PanelGap = 26f;

    private IReadOnlyList<Panel> _panels = [];

    public MapReadout()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        UiFonts.EnsureLoaded();
    }

    public void SetPanels(params IReadOnlyList<Panel> panels)
    {
        _panels = panels;
        QueueRedraw();
    }

    public override void _Draw()
    {
        float y = 12f;
        foreach (var panel in _panels)
        {
            HudDraw.Text(this, new Vector2(0f, y), panel.Title, DesignTokens.Text2, HudDraw.SmallSize);
            y += RowStep;
            float nameEnd = HudDraw.Text(
                this,
                new Vector2(0f, y),
                panel.Name,
                panel.Color,
                HudDraw.NameSize,
                font: UiFonts.Semi
            );
            HudDraw.Text(this, new Vector2(nameEnd + 8f, y), panel.Kind, DesignTokens.TextHi);
            y += RowStep + 3f;
            foreach (var gauge in panel.Gauges)
            {
                HudDraw.Text(this, new Vector2(0f, y), gauge.Name, DesignTokens.Text2);
                var bar = new Rect2(BarAt, y - 7f, BarWide, 5f);
                if (gauge.Blocks)
                    HudDraw.BarBlocks(this, bar, gauge.Value, gauge.Color, gap: 2f);
                else
                    HudDraw.Bar(this, bar, gauge.Value, gauge.Color);
                HudDraw.Text(this, new Vector2(BarAt + BarWide + 10f, y), gauge.Text, DesignTokens.TextHi);
                y += RowStep;
            }
            foreach (var (name, text) in panel.Facts)
            {
                HudDraw.Text(this, new Vector2(0f, y), name, DesignTokens.Text2);
                HudDraw.Text(this, new Vector2(BarAt, y), text, DesignTokens.TextHi);
                y += RowStep;
            }
            y += PanelGap;
        }
    }
}
