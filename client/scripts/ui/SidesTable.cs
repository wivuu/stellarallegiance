using System;
using System.Linq;
using Godot;

namespace StellarAllegiance.Ui;

// The figures of more than two sides: a line for each, in its color, under the names of the figures. Two sides stand
// against each other in TeamBars instead.
public sealed partial class SidesTable : Control
{
    public readonly record struct Side(byte Team, string Name, bool Out, int[] Figures);

    private const float RowHeight = 34f;
    private const float FigureWidth = 44f;

    private readonly string[] _titles;
    private Side[] _sides = [];

    public SidesTable(params string[] titles)
    {
        _titles = titles;
        MouseFilter = MouseFilterEnum.Ignore;
    }

    public void Set(Side[] sides)
    {
        if (sides.Length == _sides.Length && sides.Zip(_sides).All(p => Same(p.First, p.Second)))
            return;
        _sides = sides;
        CustomMinimumSize = new Vector2(0, (sides.Length + 1) * RowHeight);
        QueueRedraw();

        static bool Same(Side a, Side b) =>
            (a.Team, a.Name, a.Out) == (b.Team, b.Name, b.Out) && a.Figures.AsSpan().SequenceEqual(b.Figures);
    }

    public override void _Draw()
    {
        float names = Size.X - _titles.Length * FigureWidth;
        for (int i = 0; i < _titles.Length; i++)
            Figure(0, i, _titles[i], DesignTokens.Text2, DesignTokens.CaptionSize);
        for (int row = 0; row < _sides.Length; row++)
        {
            var side = _sides[row];
            float top = (row + 1) * RowHeight;
            DrawRect(new Rect2(0f, top, Size.X, 1f), DesignTokens.BorderLo);
            var color = side.Out ? DesignTokens.TextDim : DesignTokens.FactionText(side.Team);
            DrawRect(
                new Rect2(0f, top + 9f, 3f, RowHeight - 18f),
                side.Out ? DesignTokens.GaugeTrack : DesignTokens.Faction(side.Team)
            );
            string name = side.Name;
            for (int cut = name.Length - 1; cut > 0 && HudDraw.Width(name, DesignTokens.BodySize) > names - 14f; cut--)
                name = side.Name[..cut].TrimEnd() + "…";
            HudDraw.Text(this, new Vector2(12f, Line(row + 1)), name, color, DesignTokens.BodySize);
            for (int i = 0; i < side.Figures.Length; i++)
                Figure(
                    row + 1,
                    i,
                    side.Figures[i].ToString(),
                    side.Out ? DesignTokens.TextDim : DesignTokens.TextHi,
                    DesignTokens.BodySize
                );
        }

        void Figure(int row, int column, string text, Color color, int size) =>
            HudDraw.Text(
                this,
                new Vector2(names + (column + 1) * FigureWidth, Line(row)),
                text,
                color,
                size,
                HorizontalAlignment.Right
            );

        static float Line(int row) => row * RowHeight + RowHeight * 0.5f + 6f;
    }
}
