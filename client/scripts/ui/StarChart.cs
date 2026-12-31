using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Lobby;

namespace StellarAllegiance.Ui;

// One sector on a StarChart. Pos is the authored place on the map diagram (+Y down); null = the chart lays the map
// out in a ring. HomeTeam is the team whose garrison stands here: where it stands is secret, and never sent.
public sealed record ChartSector(
    uint Id,
    string Name,
    float Radius,
    Vector2? Pos,
    int? HomeTeam,
    AsteroidKind Asteroids,
    int Rocks,
    float Dust, // 0..1
    Color Sun,
    Color Sky,
    Color DustColor,
    PlanetType? Planet = null, // the largest one in its sky
    Color PlanetColor = default
);

// A whole map: its sectors and the gates between them, as pairs of sector ids.
public sealed record ChartMap(List<ChartSector> Sectors, List<(uint A, uint B)> Links)
{
    public bool Same(ChartMap? other) =>
        other is not null && Sectors.SequenceEqual(other.Sectors) && Links.SequenceEqual(other.Links);

    // The map a public listing shows, or null when its server sends none.
    public static ChartMap? From(ListingGame? game)
    {
        if (game?.Sectors is not { Length: > 0 } sectors)
            return null;
        var links = new List<(uint, uint)>();
        for (int i = 0; i + 1 < game.Links?.Length; i += 2)
            links.Add(((uint)game.Links[i], (uint)game.Links[i + 1]));
        return new ChartMap(
            [
                .. sectors.Select(
                    (s, i) =>
                        new ChartSector(
                            (uint)i,
                            s.Name,
                            s.Radius,
                            s is { X: { } x, Y: { } y } ? new Vector2(x, y) : null,
                            s.Home,
                            (AsteroidKind)s.Asteroids,
                            s.Rocks,
                            s.Dust,
                            Rgb(s.Sun),
                            Rgb(s.Sky),
                            Rgb(s.DustColor),
                            PlanetOf(s.Planet),
                            Rgb(s.PlanetColor)
                        )
                ),
            ],
            links
        );
    }

    // 0xRRGGBB, as maps are sent.
    public static Color Rgb(uint color) => Color.Color8((byte)(color >> 16), (byte)(color >> 8), (byte)color);

    // PlanetType + 1, as maps are sent; 0 = no planet.
    public static PlanetType? PlanetOf(int sent) => sent > 0 ? (PlanetType)(sent - 1) : null;

    // A map's garrisons as one home team: null when nobody or more than one team stands there.
    public static int? HomeOf(IEnumerable<int> teams)
    {
        int? home = null;
        foreach (int team in teams)
        {
            if (home is int other && other != team)
                return null;
            home = team;
        }
        return home;
    }
}

// The map as a star chart: the one drawing of a map in the list of games, the lobby, the map picker and the hangar.
// Every sector is a circle at its true size beside the others, with its sun, asteroids and dust inside; a home sector
// has a double ring in its team's color. Diamonds on the rims are gates, joined by lines.
//
// Framed draws the round chart with its graduated rim, sky lines and stars. Without it, only the sectors are drawn and
// fill the control, for small pictures.
public sealed partial class StarChart : Control
{
    // The layout works in units of a chart with this radius; pixels come last.
    private const float Rim = 300f;
    private const float RimOuter = 316f; // the graduated ring around it
    private const float Inside = 281f; // sectors and names stay within this
    private const float MaxSector = 70f;
    private const float SectorGap = 28f;
    private const float NameRoom = 22f;
    private const int MostRocks = 160; // dots in the sector with the most asteroids

    private static readonly Color Ground = Color.FromHtml("0C1117");
    private static readonly Color Line = Color.FromHtml("E3EAEE");
    private static readonly Color RimLine = Color.FromHtml("C6D0D7");
    private static readonly Color Grid = Color.FromHtml("9FB2C0");
    private static readonly Color RockDot = Color.FromHtml("D5DDE2");

    private bool _framed = true;
    private bool _names = true;
    private ChartMap? _map;
    private uint? _highlight;
    private float _pulse;
    private readonly Control _marks = new() { MouseFilter = MouseFilterEnum.Ignore };

    // The layout, in chart units.
    private readonly List<Vector2> _at = [];
    private readonly List<float> _radii = [];
    private readonly List<Vector2[]> _links = [];
    private readonly List<Vector2> _gates = [];
    private float _unitsPerU; // chart units per world unit
    private List<(Vector2[] Points, Color[] Colors)> _skyLines = [];
    private GradientTexture2D? _ground;

    // From chart units to pixels.
    private float _scale = 1f;
    private Vector2 _middle;

    public bool Framed
    {
        get => _framed;
        set
        {
            _framed = value;
            QueueRedraw();
        }
    }

    public bool Names
    {
        get => _names;
        set
        {
            _names = value;
            QueueRedraw();
        }
    }

    // This sector pulses (the hangar's selected base).
    public uint? HighlightSector
    {
        get => _highlight;
        set
        {
            _highlight = value;
            _marks.QueueRedraw();
        }
    }

    public ChartMap? Map => _map;

    // How long a sector of this radius is drawn, in pixels. For a scale bar beside the chart.
    public float PixelsFor(float radius)
    {
        Fit();
        return radius * _unitsPerU * _scale;
    }

    public StarChart()
    {
        UiFonts.EnsureLoaded();
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
        _marks.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _marks.Draw += DrawHighlight;
        AddChild(_marks);
    }

    public void SetMap(ChartMap? map)
    {
        if (map is null ? _map is null : map.Same(_map))
            return;
        _map = map;
        Layout();
        QueueRedraw();
        _marks.QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (_highlight is null || !IsVisibleInTree())
            return;
        _pulse = (_pulse + (float)delta * 3f) % Mathf.Tau;
        _marks.QueueRedraw();
    }

    // ---- layout ----------------------------------------------------------------------------------------------------

    private void Layout()
    {
        _at.Clear();
        _radii.Clear();
        _links.Clear();
        _gates.Clear();
        _skyLines = [];
        if (_map is not { Sectors.Count: > 0 } map)
            return;

        var places = Places(map.Sectors);
        float largest = map.Sectors.Max(s => Mathf.Max(s.Radius, 1f));

        // The widest spread at which every circle and its name still lies inside the rim. A sector's size follows from
        // it: as large as the closest pair allows, the same scale for all.
        float spread = 240f,
            perU;
        for (; ; spread -= 4f)
        {
            perU = MaxSector / largest;
            for (int i = 0; i < places.Length; i++)
            for (int j = i + 1; j < places.Length; j++)
                perU = Mathf.Min(
                    perU,
                    (places[i].DistanceTo(places[j]) * spread - SectorGap) / (map.Sectors[i].Radius + map.Sectors[j].Radius)
                );
            perU = Mathf.Max(perU, 6f / largest);
            if (spread <= 60f || Fits())
                break;
        }
        _unitsPerU = perU;
        for (int i = 0; i < places.Length; i++)
        {
            _at.Add(places[i] * spread);
            _radii.Add(map.Sectors[i].Radius * perU);
        }

        var index = new Dictionary<uint, int>();
        for (int i = 0; i < map.Sectors.Count; i++)
            index[map.Sectors[i].Id] = i;
        foreach (var (a, b) in map.Links)
            if (index.TryGetValue(a, out int from) && index.TryGetValue(b, out int to) && from != to)
                AddLink(from, to);
        _skyLines = SkyLines(map);

        bool Fits()
        {
            for (int i = 0; i < places.Length; i++)
                if (places[i].Length() * spread + map.Sectors[i].Radius * perU + NameRoom > Inside)
                    return false;
            return true;
        }
    }

    // Where the sectors stand, the farthest at distance 1 from the middle.
    private static Vector2[] Places(List<ChartSector> sectors)
    {
        var places = new Vector2[sectors.Count];
        bool authored = sectors.Exists(s => s.Pos is not null);
        for (int i = 0; i < places.Length; i++)
            places[i] =
                authored ? sectors[i].Pos ?? Vector2.Zero
                : places.Length == 1 ? Vector2.Zero
                : Vector2.FromAngle(Mathf.Pi + Mathf.Tau * i / places.Length);

        Vector2 low = places[0],
            high = places[0];
        foreach (var place in places)
        {
            low = low.Min(place);
            high = high.Max(place);
        }
        Vector2 middle = (low + high) / 2f;
        float reach = Mathf.Max(places.Max(p => p.DistanceTo(middle)), 0.001f);
        for (int i = 0; i < places.Length; i++)
            places[i] = (places[i] - middle) / reach;
        return places;
    }

    // A line from rim to rim with a gate at each end. It bends around a sector that stands in the way.
    private void AddLink(int from, int to)
    {
        Vector2 a = _at[from],
            b = _at[to];
        Vector2 side = (b - a).Normalized().Orthogonal();
        float bend = 0f;
        for (int i = 0; i < _at.Count; i++)
        {
            if (i == from || i == to)
                continue;
            float along = (_at[i] - a).Dot(b - a) / a.DistanceSquaredTo(b);
            if (along is <= 0.05f or >= 0.95f)
                continue;
            float off = (_at[i] - a).Dot(side);
            float clear = _radii[i] + 12f;
            if (Mathf.Abs(off) < clear)
                bend = off > 0f ? off - clear : off + clear;
        }

        const int Steps = 48;
        var points = new List<Vector2>();
        Vector2 control = (a + b) / 2f + side * bend * 2f;
        Vector2 last = a;
        for (int i = 0; i <= Steps; i++)
        {
            float t = i / (float)Steps;
            Vector2 p = a.Lerp(control, t).Lerp(control.Lerp(b, t), t);
            bool outside = p.DistanceTo(a) > _radii[from] && p.DistanceTo(b) > _radii[to];
            if (outside && points.Count == 0)
                points.Add(OnRim(last, p, a, _radii[from]));
            if (outside)
                points.Add(p);
            else if (points.Count > 0)
            {
                points.Add(OnRim(p, last, b, _radii[to]));
                break;
            }
            last = p;
        }
        if (points.Count < 2)
            return;
        _links.Add([.. points]);
        _gates.Add(points[0]);
        _gates.Add(points[^1]);

        static Vector2 OnRim(Vector2 inside, Vector2 outside, Vector2 middle, float radius)
        {
            float near = inside.DistanceTo(middle),
                far = outside.DistanceTo(middle);
            return inside.Lerp(outside, Mathf.Clamp((radius - near) / Mathf.Max(far - near, 0.001f), 0f, 1f));
        }
    }

    // Faint contour lines over the ground, each in the sky color of the sectors nearest to it.
    private List<(Vector2[], Color[])> SkyLines(ChartMap map)
    {
        const float Step = 6f;
        const int Side = (int)(Rim * 2 / Step) + 1;
        int seed = 17;
        foreach (var sector in map.Sectors)
            seed = seed * 31 + sector.Name.Length * 7 + (int)sector.Radius + (int)sector.Id;
        using var noise = new FastNoiseLite
        {
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            Seed = seed,
            Frequency = 0.0052f,
            FractalOctaves = 2,
            FractalGain = 0.35f,
        };
        var height = new float[Side, Side];
        for (int y = 0; y < Side; y++)
        for (int x = 0; x < Side; x++)
            height[x, y] = noise.GetNoise2D(x * Step - Rim, y * Step - Rim);

        var lines = new List<(Vector2[], Color[])>();
        foreach (float level in new[] { -0.42f, -0.28f, -0.14f, 0f, 0.14f, 0.28f, 0.42f })
        foreach (var chain in Chains(height, level))
            Cut(chain);
        return lines;

        // The part of a line inside the rim, colored point by point.
        void Cut(List<Vector2> chain)
        {
            var points = new List<Vector2>();
            for (int i = 0; i < chain.Count; i++)
            {
                bool inside = chain[i].Length() < Rim - 1f;
                bool before = i > 0 && chain[i - 1].Length() < Rim - 1f;
                if (i > 0 && inside != before)
                {
                    float a = chain[i - 1].Length(),
                        b = chain[i].Length();
                    points.Add(chain[i - 1].Lerp(chain[i], Mathf.Clamp((Rim - 1f - a) / (b - a), 0f, 1f)));
                }
                if (inside)
                    points.Add(chain[i]);
                else if (before)
                    Finish();
            }
            Finish();

            void Finish()
            {
                if (points.Count > 2)
                    lines.Add(([.. points], [.. points.Select(SkyAt)]));
                points.Clear();
            }
        }

        Color SkyAt(Vector2 point)
        {
            float r = 0f,
                g = 0f,
                b = 0f,
                sum = 0f;
            for (int i = 0; i < _at.Count; i++)
            {
                Color sky = Pastel(map.Sectors[i].Sky);
                float weight = 1f / (point.DistanceSquaredTo(_at[i]) + 900f);
                weight *= weight;
                (r, g, b, sum) = (r + sky.R * weight, g + sky.G * weight, b + sky.B * weight, sum + weight);
            }
            return new Color(r / sum, g / sum, b / sum, 0.21f);
        }
    }

    // Marching squares: the lines where the height field crosses a level, each joined up into one run of points.
    private static List<List<Vector2>> Chains(float[,] height, float level)
    {
        int side = height.GetLength(0);
        float step = Rim * 2 / (side - 1);
        var ends = new Dictionary<int, (int A, int B)>(); // each crossed edge of the grid → the edges it is joined to
        var crossed = new int[4];
        for (int y = 0; y < side - 1; y++)
        for (int x = 0; x < side - 1; x++)
        {
            int count = 0;
            int top = Edge(x, y, false),
                right = Edge(x + 1, y, true),
                bottom = Edge(x, y + 1, false),
                left = Edge(x, y, true);
            bool a = height[x, y] > level,
                b = height[x + 1, y] > level,
                c = height[x + 1, y + 1] > level,
                d = height[x, y + 1] > level;
            if (a != b)
                crossed[count++] = top;
            if (b != c)
                crossed[count++] = right;
            if (c != d)
                crossed[count++] = bottom;
            if (d != a)
                crossed[count++] = left;
            for (int i = 0; i + 1 < count; i += 2)
            {
                Join(crossed[i], crossed[i + 1]);
                Join(crossed[i + 1], crossed[i]);
            }
        }

        var chains = new List<List<Vector2>>();
        foreach (bool open in new[] { true, false }) // the lines that end at the border first, then the closed ones
        foreach (int start in ends.Keys.ToArray())
        {
            if (!ends.TryGetValue(start, out var first) || (open && first.B >= 0))
                continue;
            var chain = new List<Vector2>();
            int at = start,
                from = -1;
            while (at >= 0 && ends.Remove(at, out var next))
            {
                chain.Add(Point(at));
                (from, at) = (at, next.A == from ? next.B : next.A);
            }
            if (!open && chain.Count > 2)
                chain.Add(chain[0]);
            chains.Add(chain);
        }
        return chains;

        int Edge(int x, int y, bool down) => 2 * (y * side + x) + (down ? 1 : 0);

        void Join(int edge, int other) => ends[edge] = ends.TryGetValue(edge, out var had) ? (had.A, other) : (other, -1);

        Vector2 Point(int edge)
        {
            int x = edge / 2 % side,
                y = edge / 2 / side;
            bool down = edge % 2 == 1;
            float from = height[x, y],
                to = down ? height[x, y + 1] : height[x + 1, y];
            float t = (level - from) / (to - from);
            return new Vector2(x + (down ? 0f : t), y + (down ? t : 0f)) * step - new Vector2(Rim, Rim);
        }
    }

    // A dark authored color as one that shows on the chart: same hue, light and soft.
    private static Color Pastel(Color color)
    {
        float peak = Mathf.Max(Mathf.Max(color.R, color.G), Mathf.Max(color.B, 0.01f));
        Color full = new(color.R / peak, color.G / peak, color.B / peak);
        return full.Lerp(Colors.White, 0.4f) * new Color(0.82f, 0.82f, 0.82f);
    }

    // The chart in the control: the rim fills it, or without a rim the sectors do.
    private void Fit()
    {
        if (_framed || _at.Count == 0)
        {
            _middle = Size / 2f;
            _scale = Mathf.Min(Size.X, Size.Y) / 2f / RimOuter;
            return;
        }
        var bounds = new Rect2(_at[0], Vector2.Zero);
        for (int i = 0; i < _at.Count; i++)
            bounds = bounds.Merge(new Rect2(_at[i] - Vector2.One * _radii[i], Vector2.One * _radii[i] * 2f));
        float edge = _names ? NameSize(false) + 14f : 8f;
        Vector2 room = new(Mathf.Max(Size.X - 24f, 1f), Mathf.Max(Size.Y - edge * 2f, 1f));
        _scale = Mathf.Min(Mathf.Min(room.X / bounds.Size.X, room.Y / bounds.Size.Y), 1.1f);
        _middle = Size / 2f - bounds.GetCenter() * _scale;
    }

    private int NameSize(bool home) =>
        Mathf.RoundToInt(Mathf.Clamp((home ? 12.25f : 11f) * (_framed ? _scale : 1f), home ? 13f : 12f, home ? 19f : 17f));

    // ---- drawing ---------------------------------------------------------------------------------------------------

    private Vector2 At(Vector2 units) => _middle + units * _scale;

    public override void _Notification(int what)
    {
        if (what == NotificationResized)
            QueueRedraw();
    }

    public override void _Draw()
    {
        Fit();
        if (_framed)
            DrawGround();
        if (_map is not { Sectors.Count: > 0 } map)
        {
            var font = UiFonts.Regular;
            const string Nothing = "No map to show";
            float width = font.GetStringSize(Nothing, fontSize: DesignTokens.LabelSize).X;
            DrawString(
                font,
                (Size / 2f + new Vector2(-width / 2f, 5f)).Round(),
                Nothing,
                fontSize: DesignTokens.LabelSize,
                modulate: DesignTokens.TextDim
            );
            return;
        }

        foreach (var link in _links)
            DrawPolyline(Pixels(link), Ground with { A = 0.6f }, 5f, true);
        foreach (var link in _links)
            DrawPolyline(Pixels(link), Line with { A = 0.8f }, 1.2f, true);
        int most = Math.Max(1, map.Sectors.Max(s => s.Rocks));
        for (int i = 0; i < map.Sectors.Count; i++)
            DrawSector(map.Sectors[i], At(_at[i]), _radii[i] * _scale, most);
        foreach (var gate in _gates)
            DrawGate(this, At(gate), Mathf.Clamp(5f * _scale, 4f, 6.5f));
        if (_names)
            DrawNames(map);
    }

    private Vector2[] Pixels(Vector2[] units)
    {
        var pixels = new Vector2[units.Length];
        for (int i = 0; i < units.Length; i++)
            pixels[i] = At(units[i]);
        return pixels;
    }

    private void DrawGround()
    {
        _ground ??= new GradientTexture2D
        {
            Width = 512,
            Height = 512,
            Fill = GradientTexture2D.FillEnum.Radial,
            FillFrom = new Vector2(0.5f, 0.5f),
            FillTo = new Vector2(1f, 0.5f),
            Gradient = new Gradient
            {
                Offsets = [0f, 0.75f, 0.994f, 1f],
                Colors =
                [
                    Color.FromHtml("151C24"),
                    Color.FromHtml("10161D"),
                    Color.FromHtml("0D1218"),
                    Color.FromHtml("0D121800"),
                ],
            },
        };
        Vector2 half = Vector2.One * Rim * _scale;
        DrawTextureRect(_ground, new Rect2(_middle - half, half * 2f), false);

        foreach (var (points, colors) in _skyLines)
            DrawPolylineColors(Pixels(points), colors, 1f, true);
        DrawGraticule();
        DrawStars();
        DrawRim();
    }

    // The sky's grid of latitude and longitude, seen at a slant: clear inside the rim, fading out beyond it.
    private void DrawGraticule()
    {
        var tilt = Basis.FromEuler(new Vector3(Mathf.DegToRad(38f), 0f, Mathf.DegToRad(-14f)));
        for (int lon = 0; lon < 360; lon += 15)
            Trace(-78, 78, turn => (turn, lon));
        for (int lat = -75; lat <= 75; lat += 15)
            Trace(0, 360, turn => (lat, turn));

        void Trace(int from, int to, Func<int, (int Lat, int Lon)> place)
        {
            var points = new List<Vector2>();
            var colors = new List<Color>();
            for (int turn = from; turn <= to; turn += 3)
            {
                var (latDeg, lonDeg) = place(turn);
                float lat = Mathf.DegToRad(latDeg),
                    lon = Mathf.DegToRad(lonDeg);
                Vector3 v =
                    tilt * new Vector3(Mathf.Cos(lat) * Mathf.Sin(lon), Mathf.Sin(lat), Mathf.Cos(lat) * Mathf.Cos(lon));
                Vector2 p = new Vector2(v.X, v.Y) * (430f / Mathf.Max(1f + v.Z, 0.05f));
                float reach = p.Length();
                if (v.Z < -0.4f || reach > 520f)
                {
                    Finish();
                    continue;
                }
                points.Add(At(p));
                colors.Add(Grid with { A = reach <= Rim ? 0.17f : 0.08f * (520f - reach) / 220f });
            }
            Finish();

            void Finish()
            {
                if (points.Count > 1)
                    DrawPolylineColors([.. points], [.. colors], 1f, true);
                points.Clear();
                colors.Clear();
            }
        }
    }

    private void DrawStars()
    {
        var random = new Random(41);
        for (int i = 0; i < 430; i++)
        {
            float x = random.NextSingle() * 1400f - 700f,
                y = random.NextSingle() * 1100f - 550f,
                kind = random.NextSingle(),
                size = random.NextSingle();
            var (radius, alpha) =
                kind < 0.6f ? (0.5f, 0.3f)
                : kind < 0.87f ? (0.6f, 0.5f)
                : (0.8f + size * 0.5f, 0.8f);
            DrawCircle(
                At(new Vector2(x, y)),
                Mathf.Max(radius * _scale, 0.55f),
                Color.FromHtml("DCE6EE") with
                {
                    A = alpha,
                },
                true,
                -1f,
                true
            );
        }
    }

    private void DrawRim()
    {
        Ring(Rim, 1f, 0.55f);
        Ring(310f, 1f, 0.32f);
        Ring(314f, 1f, 0.32f);
        for (int degree = 0; degree < 360; degree += 2)
            Tick(degree, 306.5f, 310f, 0.32f);
        for (int degree = 0; degree < 360; degree += 10)
            Tick(degree, degree % 90 == 0 ? 292f : 300f, degree % 90 == 0 ? 310f : 305f, 0.65f);
        for (int degree = 0; degree < 360; degree += 20)
            DrawArc(
                _middle,
                312f * _scale,
                Mathf.DegToRad(degree),
                Mathf.DegToRad(degree + 10),
                16,
                RimLine with
                {
                    A = 0.42f,
                },
                3f * _scale,
                true
            );

        void Ring(float radius, float width, float alpha) =>
            DrawArc(_middle, radius * _scale, 0f, Mathf.Tau, 180, RimLine with { A = alpha }, width, true);

        void Tick(float degree, float from, float to, float alpha)
        {
            Vector2 way = Vector2.FromAngle(Mathf.DegToRad(degree));
            DrawLine(At(way * from), At(way * to), RimLine with { A = alpha }, 1f, true);
        }
    }

    private void DrawSector(ChartSector sector, Vector2 middle, float radius, int mostRocks)
    {
        DrawCircle(middle, radius, Ground with { A = 0.82f }, true, -1f, true);
        Color? team = sector.HomeTeam is int home ? DesignTokens.FactionText(home) : null;
        if (team is { } tint)
            DrawCircle(middle, radius, tint with { A = 0.08f }, true, -1f, true);
        if (sector.Dust > 0f)
            DrawDust(sector, middle, radius);
        DrawRocks(sector, middle, radius, mostRocks);

        DrawArc(middle, radius, 0f, Mathf.Tau, 72, team ?? Line with { A = 0.7f }, team is null ? 1.2f : 1.7f, true);
        if (team is { } ring)
            DrawArc(middle, radius + Mathf.Max(4f * _scale, 3.5f), 0f, Mathf.Tau, 72, ring with { A = 0.5f }, 1f, true);

        float sun = Mathf.Clamp(radius * 0.075f, 2.2f, 6f);
        DrawCircle(middle, sun + 2.5f, Ground, true, -1f, true);
        DrawCircle(middle, sun, sector.Sun.Lerp(Colors.White, 0.35f), true, -1f, true);
        if (sector.Planet is { } planet)
            DrawPlanet(
                this,
                middle + new Vector2(1f, -1f).Normalized() * radius * 0.56f,
                Mathf.Clamp(radius * 0.13f, 3f, 9f) * (planet == PlanetType.GasGiant ? 1.25f : 1f),
                planet,
                sector.PlanetColor
            );
    }

    // A small globe lit from the sun in the middle of the sector, with one plain mark for its kind.
    internal static void DrawPlanet(CanvasItem item, Vector2 at, float radius, PlanetType kind, Color color)
    {
        Color day = Pastel(color),
            night = day.Lerp(Ground, 0.68f),
            mark = day.Lerp(Ground, 0.45f);
        Vector2 toSun = new Vector2(-1f, 1f).Normalized();
        item.DrawCircle(at, radius + 2f, Ground, true, -1f, true);
        item.DrawCircle(at, radius, night, true, -1f, true);
        item.DrawCircle(at + toSun * radius * 0.2f, radius * 0.8f, day, true, -1f, true);
        if (radius < 4f)
            return;
        switch (kind)
        {
            case PlanetType.GasGiant: // bands
                foreach (float down in new[] { -0.4f, 0.05f, 0.45f })
                {
                    float half = radius * Mathf.Sqrt(1f - down * down) * 0.92f;
                    item.DrawLine(
                        at + new Vector2(-half, down * radius),
                        at + new Vector2(half, down * radius),
                        mark,
                        1f,
                        true
                    );
                }
                break;
            case PlanetType.Rocky: // craters
                item.DrawCircle(at + new Vector2(-0.35f, 0.05f) * radius, radius * 0.24f, mark, true, -1f, true);
                item.DrawCircle(at + new Vector2(0.2f, 0.4f) * radius, radius * 0.16f, mark, true, -1f, true);
                break;
            case PlanetType.Terran: // its air
                item.DrawArc(at, radius + 1.2f, 0f, Mathf.Tau, 32, day with { A = 0.55f }, 1f, true);
                break;
            case PlanetType.Ice: // a crack
                item.DrawPolyline(
                    [
                        at + new Vector2(-0.7f, 0.1f) * radius,
                        at + new Vector2(-0.1f, -0.15f) * radius,
                        at + new Vector2(0.1f, 0.3f) * radius,
                        at + new Vector2(0.65f, 0.1f) * radius,
                    ],
                    mark,
                    1f,
                    true
                );
                break;
            case PlanetType.Lava: // glowing all round, the night side too
                item.DrawArc(at, radius * 0.92f, 0f, Mathf.Tau, 32, day, 1f, true);
                break;
        }
    }

    private void DrawDust(ChartSector sector, Vector2 middle, float radius)
    {
        Color color = Pastel(sector.DustColor) with { A = 0.18f + 0.3f * Mathf.Clamp(sector.Dust, 0f, 1f) };
        Vector2 along = new Vector2(1f, -1f).Normalized(),
            across = new Vector2(1f, 1f).Normalized();
        float step = Mathf.Max(2.6f * _scale, 3.4f);
        for (float off = step * Mathf.Ceil(-radius / step); off < radius; off += step)
        {
            float half = Mathf.Sqrt(Mathf.Max(radius * radius - off * off, 0f));
            DrawLine(middle + across * off - along * half, middle + across * off + along * half, color, 1f, true);
        }
    }

    // As many dots as the sector has asteroids next to the fullest one, spread the way the rocks lie.
    private void DrawRocks(ChartSector sector, Vector2 middle, float radius, int most)
    {
        if (sector.Asteroids == AsteroidKind.None || sector.Rocks <= 0)
            return;
        float room = Mathf.Clamp(radius / 60f, 0.15f, 1f);
        int dots = Mathf.CeilToInt(MostRocks * room * sector.Rocks / most);
        var random = new Random((int)sector.Id * 977 + 5);
        for (int i = 0; i < dots; i++)
        {
            float reach =
                sector.Asteroids == AsteroidKind.Belt
                    ? 0.58f + 0.26f * random.NextSingle()
                    : Mathf.Sqrt(Mathf.Lerp(0.03f, 0.88f, random.NextSingle()));
            Vector2 at = middle + Vector2.FromAngle(random.NextSingle() * Mathf.Tau) * reach * radius;
            float size = 0.45f + 0.6f * random.NextSingle() * random.NextSingle();
            DrawCircle(at, Mathf.Max(size * _scale, 0.6f), RockDot with { A = 0.72f }, true, -1f, true);
        }
    }

    internal static void DrawGate(CanvasItem item, Vector2 at, float half)
    {
        Vector2[] corners =
        [
            at + Vector2.Up * half,
            at + Vector2.Right * half,
            at + Vector2.Down * half,
            at + Vector2.Left * half,
        ];
        item.DrawColoredPolygon(corners, Ground);
        item.DrawPolyline([.. corners, corners[0]], Color.FromHtml("EDF1F3"), 1.2f, true);
    }

    private void DrawHighlight()
    {
        if (
            _highlight is not uint id
            || _map is not { } map
            || map.Sectors.FindIndex(s => s.Id == id) is not (>= 0 and var i)
        )
            return;
        Fit();
        float wave = 0.5f + 0.5f * Mathf.Sin(_pulse);
        float radius = _radii[i] * _scale;
        _marks.DrawCircle(At(_at[i]), radius, DesignTokens.Accent with { A = 0.08f + 0.1f * wave }, true, -1f, true);
        _marks.DrawArc(
            At(_at[i]),
            radius,
            0f,
            Mathf.Tau,
            72,
            DesignTokens.Accent with
            {
                A = 0.5f + 0.4f * wave,
            },
            2.5f,
            true
        );
    }

    // ---- names -----------------------------------------------------------------------------------------------------

    private static readonly Color NameColor = Color.FromHtml("DCE3E7");

    // A home sector's name runs along its ring; the others stand beside the circle, wherever the least is in the way.
    private void DrawNames(ChartMap map)
    {
        var taken = new List<Rect2>();
        for (int i = 0; i < map.Sectors.Count; i++)
            if (map.Sectors[i].HomeTeam is int team && OnRing(i))
                DrawAlongRing(i, map.Sectors[i].Name, Tint(team), taken);
        for (int i = 0; i < map.Sectors.Count; i++)
            if (map.Sectors[i].HomeTeam is not int team)
                DrawBeside(i, map.Sectors[i].Name, NameColor, taken);
            else if (!OnRing(i))
                DrawBeside(i, map.Sectors[i].Name, Tint(team), taken);

        bool OnRing(int sector) => _radii[sector] * _scale > 48f; // letters on a smaller ring lean too far

        static Color Tint(int team) => DesignTokens.FactionText(team).Lerp(Colors.White, 0.12f);
    }

    private void DrawAlongRing(int sector, string name, Color color, List<Rect2> taken)
    {
        var font = UiFonts.Regular;
        int size = NameSize(true);
        Vector2 middle = At(_at[sector]);
        float radius = _radii[sector] * _scale + Mathf.Max(4f * _scale, 3.5f) + 6f;
        float width = 0f;
        foreach (char letter in name)
            width += font.GetStringSize(letter.ToString(), fontSize: size).X;

        bool below = Blocked(-Mathf.Pi / 2f) && !Blocked(Mathf.Pi / 2f);
        if (below)
            radius += font.GetAscent(size) * 0.75f;
        float x = -width / 2f;
        foreach (char letter in name)
        {
            string text = letter.ToString();
            float step = font.GetStringSize(text, fontSize: size).X;
            float turn = (x + step / 2f) / radius;
            float angle = below ? Mathf.Pi / 2f - turn : -Mathf.Pi / 2f + turn;
            DrawSetTransform(middle + Vector2.FromAngle(angle) * radius, below ? -turn : turn);
            Text(font, new Vector2(-step / 2f, 0f), text, size, color);
            x += step;
        }
        DrawSetTransform(Vector2.Zero);
        float across = Mathf.Sin(Mathf.Min(width / 2f / radius, Mathf.Pi / 2f)) * (radius + size);
        float near = Mathf.Cos(Mathf.Min(width / 2f / radius, Mathf.Pi / 2f)) * radius;
        taken.Add(
            new Rect2(
                middle.X - across,
                middle.Y + (below ? near - size : -radius - size),
                across * 2f,
                radius + size - near + size
            )
        );

        // A gate in the way of the name, at the top or the bottom of the ring.
        bool Blocked(float towards)
        {
            float half = width / 2f / radius + 0.12f;
            foreach (var gate in _gates)
                if (
                    Mathf.Abs(gate.DistanceTo(_at[sector]) - _radii[sector]) < 1f
                    && Mathf.Abs(Mathf.AngleDifference((gate - _at[sector]).Angle(), towards)) < half
                )
                    return true;
            return false;
        }
    }

    private void DrawBeside(int sector, string name, Color color, List<Rect2> taken)
    {
        var font = UiFonts.Regular;
        int size = NameSize(false);
        Vector2 box = new(font.GetStringSize(name, fontSize: size).X, size);
        Vector2 middle = At(_at[sector]);
        float radius = _radii[sector] * _scale;

        Rect2 best = default;
        float least = float.MaxValue;
        (float X, float Y)[] sides =
        [
            (0, 1),
            (0, -1),
            (0.7f, 0.7f),
            (-0.7f, 0.7f),
            (0.7f, -0.7f),
            (-0.7f, -0.7f),
            (1, 0),
            (-1, 0),
        ];
        float worse = 0f;
        foreach (var (x, y) in sides)
        {
            // The box's nearest side touches the ring with a small gap.
            Vector2 at = middle + new Vector2(x, y) * (radius + 9f);
            Try(at + new Vector2(Mathf.Sign(x) * box.X / 2f, y * box.Y / 2f));
        }
        // Under or over the circle, just beside a line that runs straight down or up from it.
        foreach (int down in new[] { 1, -1 })
        foreach (int right in new[] { 1, -1 })
            Try(middle + new Vector2(right * (box.X / 2f + 9f), down * (radius + 9f + box.Y / 2f)));
        if (least >= 5f)
            return; // no room: better no name than one across another sector
        taken.Add(best);
        Text(font, new Vector2(best.Position.X, best.Position.Y + size * 0.86f).Round(), name, size, color);

        void Try(Vector2 center)
        {
            var rect = new Rect2(center - box / 2f, box);
            float cost = worse + Cost(rect.Grow(3f));
            worse += 0.1f;
            if (cost >= least)
                return;
            least = cost;
            best = rect;
        }

        float Cost(Rect2 rect)
        {
            float cost = 0f;
            foreach (var other in taken)
                if (other.Intersects(rect))
                    cost += 5f;
            for (int i = 0; i < _at.Count; i++)
            {
                Vector2 near = At(_at[i]).Clamp(rect.Position, rect.End);
                if (i != sector && near.DistanceTo(At(_at[i])) < _radii[i] * _scale + 4f)
                    cost += 5f;
            }
            foreach (var link in _links)
            foreach (var point in link)
                if (rect.HasPoint(At(point)))
                {
                    cost += 3f;
                    break;
                }
            foreach (var gate in _gates)
                if (rect.Grow(4f).HasPoint(At(gate)))
                    cost += 3f;
            if (_framed)
            {
                Vector2 far = (rect.GetCenter() - _middle).Abs() + rect.Size / 2f;
                if (far.Length() > (Rim - 6f) * _scale)
                    cost += 4f;
            }
            else if (!new Rect2(Vector2.Zero, Size).Encloses(rect))
                cost += 4f;
            return cost;
        }
    }

    private void Text(Font font, Vector2 at, string text, int size, Color color)
    {
        DrawStringOutline(font, at, text, fontSize: size, size: 5, modulate: DesignTokens.Void with { A = 0.85f });
        DrawString(font, at, text, fontSize: size, modulate: color);
    }
}

// A chart as large as its place allows, with the legend and the scale in the lower corners.
public sealed partial class ChartView : Control
{
    private readonly Container _legend = ChartLegend.Column();
    private readonly ChartScale _scale;

    public StarChart Chart { get; } = new();

    public ChartView()
    {
        SizeFlagsVertical = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(0, 180);
        MouseFilter = MouseFilterEnum.Ignore;
        Chart.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect, LayoutPresetMode.Minsize, 6);
        AddChild(Chart);
        AddChild(_legend);
        _legend.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomLeft, LayoutPresetMode.Minsize);
        _legend.GrowVertical = GrowDirection.Begin;
        _scale = new ChartScale(Chart);
        AddChild(_scale);
        _scale.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomRight, LayoutPresetMode.Minsize);
        Resized += () =>
        {
            // In a very small place there is only room for the chart itself.
            bool roomy = Size.Y >= 250f;
            _legend.Visible = _scale.Visible = Chart.Names = roomy;
        };
    }
}

// What the marks on a StarChart mean.
public static class ChartLegend
{
    // In one line that wraps, for under a chart.
    public static Container Row()
    {
        var row = new HFlowContainer { Alignment = FlowContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("h_separation", 22);
        row.AddThemeConstantOverride("v_separation", 4);
        return Fill(row, UiKit.TextStyle.Caption);
    }

    // One below the other, for a corner beside a large chart.
    public static Container Column()
    {
        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 2);
        return Fill(column, UiKit.TextStyle.Label);
    }

    // The longest name last: in a corner beside the round chart there is the most room at the bottom.
    private static Container Fill(Container into, UiKit.TextStyle style)
    {
        into.MouseFilter = Control.MouseFilterEnum.Ignore;
        Add("Dust", DrawDust);
        Add("Planet", DrawPlanet);
        Add("Gate", (icon, middle) => StarChart.DrawGate(icon, middle, 5f));
        Add("Asteroids", DrawAsteroids);
        Add("Home sector", DrawHome);
        return into;

        void Add(string name, Action<Control, Vector2> draw)
        {
            var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            row.AddThemeConstantOverride("separation", 10);
            var icon = new Control
            {
                CustomMinimumSize = new Vector2(18, 18),
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            icon.Draw += () => draw(icon, icon.Size / 2f);
            row.AddChild(icon);
            row.AddChild(UiKit.MakeLabel(name, style));
            into.AddChild(row);
        }
    }

    private static void DrawHome(Control icon, Vector2 middle)
    {
        icon.DrawArc(middle, 5f, 0f, Mathf.Tau, 32, DesignTokens.TextHi, 1.5f, true);
        icon.DrawArc(middle, 8f, 0f, Mathf.Tau, 32, DesignTokens.TextHi with { A = 0.5f }, 1f, true);
    }

    private static void DrawPlanet(Control icon, Vector2 middle) =>
        StarChart.DrawPlanet(icon, middle, 5.5f, PlanetType.GasGiant, DesignTokens.TextIdle);

    private static void DrawAsteroids(Control icon, Vector2 middle)
    {
        Vector2[] dots = [new(-6, 3), new(-3, -5), new(0, 1), new(3, 6), new(5, -3), new(7, 3)];
        foreach (var dot in dots)
            icon.DrawCircle(middle + dot, 1.1f, DesignTokens.TextIdle, true, -1f, true);
    }

    private static void DrawDust(Control icon, Vector2 middle)
    {
        for (int i = -1; i <= 1; i++)
            icon.DrawLine(
                middle + new Vector2(-6 + i * 4, 6),
                middle + new Vector2(6 + i * 4, -6),
                DesignTokens.Text2,
                1f,
                true
            );
    }
}

// How large the sectors of a chart are: a bar of a round length, drawn at the chart's scale.
public sealed partial class ChartScale : Control
{
    private static readonly int[] Lengths = [500, 1000, 2000, 5000, 10_000, 20_000, 50_000];

    private readonly StarChart _chart;

    public ChartScale(StarChart chart)
    {
        _chart = chart;
        CustomMinimumSize = new Vector2(150, 58);
        MouseFilter = MouseFilterEnum.Ignore;
        chart.Draw += QueueRedraw; // a new map or size
    }

    public override void _Draw()
    {
        if (_chart.Map is not { Sectors.Count: > 0 })
            return;
        int length = Lengths[0];
        foreach (int longer in Lengths)
            if (_chart.PixelsFor(longer) <= 110f)
                length = longer;
        float width = _chart.PixelsFor(length);
        if (width > Size.X)
            return;

        float right = Size.X;
        Text("Sector size", 8f);
        DrawRect(new Rect2(right - width, 26f, width, 5f), DesignTokens.TextHi, false, 1f);
        DrawRect(new Rect2(right - width, 26f, width / 2f, 5f), DesignTokens.TextHi);
        Text(string.Create(CultureInfo.InvariantCulture, $"{length:N0} u"), 46f);

        void Text(string text, float middle)
        {
            float w = UiFonts.Regular.GetStringSize(text, HorizontalAlignment.Left, -1, DesignTokens.LabelSize).X;
            UiDraw.TextMiddle(this, new Vector2(right - w, middle), text, DesignTokens.Text2, DesignTokens.LabelSize);
        }
    }
}
