using System.Collections.Generic;
using Godot;

// The shadow that a planet casts across the sector. Its soft edge is hundreds of units wide, more than anything in it, so
// every object gets one brightness, by where it stands, in steps of an eighth. The sun is a single light for the whole
// sector, which cannot be dimmed for one object: those outside full sunlight are taken off it, and three lights of a half,
// a quarter and an eighth of its strength light them in every combination. Looks only: the server knows nothing of it.
public sealed class PlanetShade
{
    private const int Full = 8; // eighths of the sunlight
    private const double Interval = 0.1; // seconds between looks at where things are
    private const int RecollectEvery = 10; // and how many of those until parts hung on a shaded object since are found

    // Render layers of what the sun itself doesn't light. All are on the first, so that they stay visible in total shade.
    private const uint Shaded = 1u << 10;
    private static readonly uint[] PartLayer = [1u << 13, 1u << 12, 1u << 11]; // an eighth, a quarter, a half

    private readonly DirectionalLight3D _sun;
    private readonly DirectionalLight3D[] _parts = new DirectionalLight3D[3];
    private readonly Starscape _sky;
    private readonly SectorView _sectors;
    private readonly Node3D[] _still; // containers whose objects stay where they are
    private readonly Node3D[] _moving;

    private sealed class Entry
    {
        public int Level = Full;
        public int Pass;
    }

    private readonly Dictionary<Node3D, Entry> _entries = [];
    private readonly List<Node3D> _gone = [];
    private double _wait;
    private int _pass;
    private uint _sector;
    private int _look; // Starscape.PlanetsVersion that the still objects were lit for

    public PlanetShade(DirectionalLight3D sun, Starscape sky, SectorView sectors, Node3D[] still, Node3D[] moving)
    {
        (_sun, _sky, _sectors, _still, _moving) = (sun, sky, sectors, still, moving);
        _sun.LightCullMask &= ~(Shaded | PartLayer[0] | PartLayer[1] | PartLayer[2]);
        for (int i = 0; i < _parts.Length; i++)
        {
            _parts[i] = new DirectionalLight3D
            {
                Name = $"SunPart{i}",
                LightCullMask = PartLayer[i],
                SkyMode = DirectionalLight3D.SkyModeEnum.LightOnly,
                Visible = false,
            };
            _sun.AddChild(_parts[i]); // turns with it
        }
    }

    public void Tick(double delta)
    {
        bool active = _sky.PlanetShadesSector;
        if (!active && _entries.Count == 0)
            return;
        bool changed = _sectors.ViewSector != _sector || _sky.PlanetsVersion != _look;
        if ((_wait -= delta) > 0 && !changed)
            return;
        _wait = Interval;
        (_sector, _look) = (_sectors.ViewSector, _sky.PlanetsVersion);
        _pass++;
        for (int i = 0; i < _parts.Length; i++)
        {
            _parts[i].Visible = active;
            _parts[i].LightColor = _sun.LightColor;
            _parts[i].LightSpecular = _sun.LightSpecular;
            _parts[i].LightEnergy = _sun.LightEnergy * (1 << i) / Full;
        }
        foreach (var group in _still)
            Light(group, active, changed);
        foreach (var group in _moving)
            Light(group, active, true);

        foreach (var (node, entry) in _entries)
            if (entry.Pass != _pass)
                _gone.Add(node);
        foreach (var node in _gone)
            _entries.Remove(node);
        _gone.Clear();
    }

    private void Light(Node3D group, bool active, bool moved)
    {
        int count = group.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            if (group.GetChild(i) is not Node3D node)
                continue;
            bool known = _entries.TryGetValue(node, out var entry);
            if (!active)
            {
                if (known)
                    Set(node, entry!, Full);
                continue; // and forget it
            }
            if (!known)
                _entries[node] = entry = new Entry();
            entry!.Pass = _pass;
            if (known && !moved)
                continue;
            // What other sectors hold is hidden, and stands at the same coordinates.
            int level =
                SectorView.SectorOf(node, _sector) == _sector
                    ? Mathf.RoundToInt(_sky.SunShareAt(node.GlobalPosition) * Full)
                    : Full;
            if (level != entry.Level || (level < Full && _pass % RecollectEvery == 0))
                Set(node, entry, level);
        }
    }

    private static void Set(Node3D node, Entry entry, int level)
    {
        entry.Level = level;
        uint layers = 1;
        if (level < Full)
        {
            layers = Shaded;
            for (int i = 0; i < PartLayer.Length; i++)
                if ((level & (1 << i)) != 0)
                    layers |= PartLayer[i];
        }
        SetLayers(node, layers);
    }

    private static void SetLayers(Node node, uint layers)
    {
        if (node is GeometryInstance3D mesh)
            mesh.Layers = layers;
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++)
            SetLayers(node.GetChild(i), layers);
    }
}
