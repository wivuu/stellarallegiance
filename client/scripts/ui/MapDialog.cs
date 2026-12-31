using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;

namespace StellarAllegiance.Ui;

// Every map this server has, with the chart of the chosen one. The host picks the next match's map here; the others
// only look.
public sealed partial class MapDialog : Dialog
{
    private IReadOnlyList<MapInfo> _maps = [];
    private string _chosen = "";
    private string _set = ""; // the one that is picked now
    private Action<string>? _onPick; // null = we may not
    private string _hostName = "";

    private readonly Dictionary<string, ListRow> _rows = [];
    private readonly StarChart _chart = new() { SizeFlagsVertical = SizeFlags.ExpandFill };
    private readonly Label _line = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
    private ScrollContainer _scroll = null!;

    public static void Open(
        Node context,
        IReadOnlyList<MapInfo> maps,
        string chosen,
        Action<string>? onPick,
        string hostName = ""
    ) =>
        Mount(
            context,
            new MapDialog
            {
                _maps = maps,
                _chosen = chosen,
                _set = chosen,
                _onPick = onPick,
                _hostName = hostName,
            }
        );

    protected override string Title => "Maps";
    protected override float Width => 980f;

    protected override void Build()
    {
        if (_maps.Count == 0)
        {
            Body.AddChild(
                UiKit.MakeLabel("This server hasn't sent its maps yet.", UiKit.TextStyle.Body, DesignTokens.Text2)
            );
            return;
        }

        var both = new HBoxContainer { CustomMinimumSize = new Vector2(0, 500) };
        both.AddThemeConstantOverride("separation", 30);
        Body.AddChild(both);

        _scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(370, 0),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        both.AddChild(_scroll);
        var list = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        list.AddThemeConstantOverride("separation", 0);
        _scroll.AddChild(list);
        foreach (var map in _maps)
        {
            var row = new ListRow { TakesFocus = false, CustomMinimumSize = new Vector2(0, 50) };
            var cells = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            cells.AddChild(Cell(map.Name, UiKit.TextStyle.Name, expand: true));
            cells.AddChild(Cell(map.Name == _set ? "Next" : "", UiKit.TextStyle.Label, expand: false));
            row.AddChild(cells);
            row.Picked += () => Choose(map.Name);
            row.Opened += Pick;
            list.AddChild(row);
            _rows[map.Name] = row;
        }

        var side = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        side.AddThemeConstantOverride("separation", 8);
        side.AddChild(_chart);
        _line.HorizontalAlignment = HorizontalAlignment.Center;
        side.AddChild(_line);
        both.AddChild(side);

        if (_onPick is not null)
            AddFoot("Play this map", Pick);
        else
            Body.AddChild(
                UiKit.MakeLabel(
                    _hostName.Length > 0 ? $"{_hostName} is the host and picks the map." : "The host picks the map.",
                    UiKit.TextStyle.Data,
                    DesignTokens.Text2
                )
            );
        Choose(_rows.ContainsKey(_chosen) ? _chosen : _maps[0].Name);

        static Label Cell(string text, UiKit.TextStyle style, bool expand)
        {
            var label = UiKit.MakeLabel(text, style);
            label.MouseFilter = MouseFilterEnum.Ignore;
            if (expand)
                label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            return label;
        }
    }

    private void Choose(string name)
    {
        _chosen = name;
        foreach (var (map, row) in _rows)
            row.Selected = map == name;
        var info = _maps.First(m => m.Name == name);
        _chart.SetMap(info.Layout);
        int sectors = info.Layout.Sectors.Count,
            sides = info.Layout.Sectors.Select(s => s.HomeTeam).OfType<int>().Distinct().Count(),
            garrisons = info.GarrisonCount;
        _line.Text =
            $"{info.Mode}, {(sides > 2 ? $"{sides} sides, " : "")}{sectors} {(sectors == 1 ? "sector" : "sectors")}, {garrisons} {(garrisons == 1 ? "garrison" : "garrisons")}";
    }

    private void Pick()
    {
        if (_onPick is not { } pick)
            return;
        Close();
        if (_chosen != _set)
            pick(_chosen);
    }

    public override void _Input(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true } key && _rows.Count > 0)
        {
            int at = _maps.Select(m => m.Name).ToList().IndexOf(_chosen);
            switch (key.Keycode)
            {
                case Key.Up or Key.Down:
                    Choose(_maps[Mathf.Clamp(at + (key.Keycode == Key.Down ? 1 : -1), 0, _maps.Count - 1)].Name);
                    _scroll.EnsureControlVisible(_rows[_chosen]);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Enter or Key.KpEnter when !key.Echo:
                    Pick();
                    GetViewport().SetInputAsHandled();
                    return;
            }
        }
        base._Input(@event);
    }
}
