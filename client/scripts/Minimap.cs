using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Always-on minimap in the bottom-left: a 2D node-link diagram of the sector graph.
// Each sector is a circle; each aleph pair is a line between the two sectors it links.
// The NODE LAYOUT is stable — sectors are placed deterministically (a ring ordered by
// sector id), so the map doesn't reshuffle even though the alephs' in-world positions
// are random. The player's current sector is haloed, and each node is tinted by which
// team(s) hold a base there (the plan's team-presence coloring).
//
// Pure overlay: it reads the subscribed Sector / Aleph / Base cache each frame and
// draws. It never touches authoritative state. Created and wired up by the Hud.
public partial class Minimap : Control
{
    private const float NodeRadius = 13f;
    private const float HaloRadius = 18f; // current-sector highlight ring
    private const float LayoutRadius = 50f; // radius of the ring the sector nodes sit on

    private static readonly Color EdgeColor = new(DesignTokens.TextHi, 0.35f); // quiet aleph link
    private static readonly Color FrontEdge = DesignTokens.Warn; // link touching a contested sector
    private static readonly Color Disputed = DesignTokens.Warn; // several sides have bases here (contested)
    private static readonly Color Neutral = DesignTokens.Text2;
    private static readonly Color HaloColor = DesignTokens.TextHi; // current-sector ring
    private static readonly Color HoverColor = new(DesignTokens.TextHi, 0.55f); // hovered-sector ring
    private static readonly Color NodeEdge = DesignTokens.Void; // dark diamond outline, and the number on a filled one

    private ConnectionManager _cm = null!;
    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;

    // Screen-space node centers from the last draw, so the F3 overview can hit-test
    // clicks against the sector nodes (see TryClickSector).
    private readonly Dictionary<uint, Vector2> _nodePos = new();

    // Reused across draws to avoid per-frame allocation.
    private readonly List<Sector> _sectorsBuf = new();
    private readonly HashSet<long> _drawnEdges = new();
    private const byte Contested = Wire.NoTeam; // in place of the side that holds a sector
    private readonly Dictionary<uint, byte> _holders = new();
    private readonly Vector2[] _diamond = new Vector2[4]; // rotated-square node marker
    private readonly Vector2[] _diamondClosed = new Vector2[5]; // _diamond + first point, for the outline

    // Hit-test a viewport-space point against the drawn sector nodes. Returns the
    // sector id of the node under the point, if any (used to retarget the F3 overview).
    public bool TryClickSector(Vector2 point, out uint sector)
    {
        foreach (var (id, p) in _nodePos)
            if (point.DistanceTo(p) <= NodeRadius + 3f)
            {
                sector = id;
                return true;
            }
        sector = 0;
        return false;
    }

    public void Init(ConnectionManager cm, WorldRenderer world, GameNetClient net)
    {
        _cm = cm;
        _net = net;
        _world = world;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore; // never eat clicks meant for the game/menu
        UiFonts.EnsureLoaded(); // custom-draw node reads its font directly, not via a Theme
    }

    public override void _Process(double delta)
    {
        Visible = !MatchFinale.Active && !Lobby.Active;
        QueueRedraw();
    }

    public override void _Draw()
    {
        // Sectors, sorted by id so the ring layout is STABLE (id -> slot never changes).
        _sectorsBuf.Clear();
        _sectorsBuf.AddRange(_world.MapSectors);
        if (_sectorsBuf.Count == 0)
            return;
        _sectorsBuf.Sort(static (a, b) => a.SectorId.CompareTo(b.SectorId));
        var sectors = _sectorsBuf;

        // Layout, in the viewport's bottom left corner: authored map-pos → a real 2D shape (star/custom); else a
        // deterministic ring (index → fixed angle, so nodes hold their places regardless of geometry).
        var origin = new Vector2(HudLayout.Side, GetViewportRect().Size.Y - HudLayout.Bottom - HudLayout.MapHeight);
        Vector2 center = origin + new Vector2(HudLayout.MapWidth, HudLayout.MapHeight) * 0.5f;
        int n = sectors.Count;
        var pos = _nodePos; // populate the field so clicks can hit-test these centers
        pos.Clear();
        bool useMapPos = sectors.Exists(s => s.HasMapPos);
        // Normalize authored positions so the widest axis just fills the layout ring.
        float maxAbs = 1f;
        if (useMapPos)
            foreach (var s in sectors)
                if (s.HasMapPos)
                    maxAbs = Mathf.Max(maxAbs, Mathf.Max(Mathf.Abs(s.MapPosX), Mathf.Abs(s.MapPosY)));
        for (int i = 0; i < n; i++)
        {
            Vector2 p = center;
            if (useMapPos)
            {
                var m = sectors[i].HasMapPos ? new Vector2(sectors[i].MapPosX, sectors[i].MapPosY) : Vector2.Zero;
                p = center + m * (LayoutRadius / maxAbs); // +Y down = screen down
            }
            else if (n > 1)
            {
                float ang = Mathf.Pi + i * (Mathf.Tau / n); // first node on the left
                p = center + new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * LayoutRadius;
            }
            pos[sectors[i].SectorId] = p;
        }

        // Hover: which sector node is under the mouse this frame (same proximity hit-test as clicks).
        uint? hovered = TryClickSector(GetLocalMousePosition(), out var hoverId) ? hoverId : null;

        // Which team(s) hold a base in each sector — computed first so contested sectors can
        // tint the aleph links that touch them (the design's front-line cue).
        _holders.Clear();
        foreach (var (sector, team) in _world.Bases.Teams)
            _holders[sector] = _holders.TryGetValue(sector, out byte other) && other != team ? Contested : team;

        // Edges: one line per aleph PAIR (dedupe by unordered sector pair). A link touching a
        // contested sector is tinted as a front line.
        _drawnEdges.Clear();
        foreach (var (sector, dest) in _world.Alephs.Links)
        {
            uint lo = sector < dest ? sector : dest;
            uint hi = sector < dest ? dest : sector;
            if (!_drawnEdges.Add(((long)lo << 32) | hi))
                continue;
            if (pos.TryGetValue(sector, out var p0) && pos.TryGetValue(dest, out var p1))
                DrawLine(p0, p1, IsContested(sector) || IsContested(dest) ? FrontEdge : EdgeColor, 2f, true);
        }

        // Nodes (drawn after edges so they sit on top of the lines). Rotated-diamond markers
        // per the design: held sectors fill with the faction colour, neutral draws hollow,
        // and the currently-viewed sector gets a pale ring. ViewSector is the sector the
        // camera is looking at — the local sector while piloting, or the F3-framed sector while
        // the tactical map is open — so the ring tracks the view in both modes.
        uint viewSector = _world.ViewSector;
        foreach (var s in sectors)
        {
            Vector2 p = pos[s.SectorId];
            bool neutral = !_holders.TryGetValue(s.SectorId, out byte holder);
            Color fill =
                neutral ? Neutral
                : holder == Contested ? Disputed
                : DesignTokens.Faction(holder);

            // Fog stale memory: a single team's base(s) here are all destroyed but still remembered.
            // Dim the tint to a hollow outline so the map reads it as lost ground, not a live hold.
            // (Disputed sectors keep the live tint — a mixed presence isn't cleanly "stale".)
            bool stale = !neutral && holder != Contested && _world.Bases.SectorTeamStale(s.SectorId, holder);

            bool current = s.SectorId == viewSector;
            bool hover = hovered == s.SectorId;
            if (current)
                DrawArc(p, HaloRadius, 0f, Mathf.Tau, 28, HaloColor, 1.5f, true); // current-sector ring
            // News about this sector: a ring that swells twice a second and fades.
            if (_net.Link.News(s.SectorId) is var (strength, good))
            {
                float beat = Mathf.PosMod(Time.GetTicksMsec() / 500f, 1f);
                var color = new Color(
                    good ? DesignTokens.Ok : DesignTokens.Warn,
                    Mathf.Min(1f, strength * 2f) * (1f - beat)
                );
                DrawArc(p, NodeRadius + 2f + beat * 14f, 0f, Mathf.Tau, 32, color, 2.5f, true);
            }
            if (hover)
                DrawArc(p, HaloRadius + 2f, 0f, Mathf.Tau, 28, HoverColor, 1.5f, true); // hovered-sector ring

            DiamondPoints(p, current || hover ? NodeRadius + 2f : NodeRadius, _diamond);
            bool hollow = neutral || stale;
            if (neutral)
                DrawPolyline(ClosedDiamond(), Neutral, 1.5f, true); // hollow outline
            else if (stale)
                DrawPolyline(ClosedDiamond(), new Color(fill, 0.4f), 1.5f, true); // stale-memory: dim hollow
            else
            {
                DrawColoredPolygon(_diamond, fill);
                DrawPolyline(ClosedDiamond(), NodeEdge, 1f, true);
            }

            string lbl = s.SectorId.ToString();
            var at = p + new Vector2(0f, 4f);
            if (hollow)
                HudDraw.Text(this, at, lbl, DesignTokens.TextHi, HudDraw.TagSize, HorizontalAlignment.Center, UiFonts.Semi);
            else // dark on the team color, which needs no edge
                DrawString(
                    UiFonts.Semi,
                    (at - new Vector2(HudDraw.Width(lbl, HudDraw.TagSize, UiFonts.Semi) * 0.5f, 0f)).Round(),
                    lbl,
                    HorizontalAlignment.Left,
                    -1,
                    HudDraw.TagSize,
                    NodeEdge
                );
        }

        // The name of the sector in view, or of the one the mouse is on.
        string name = _world.SectorName(hovered ?? viewSector);
        if (!string.IsNullOrEmpty(name))
            HudDraw.Text(
                this,
                origin + new Vector2(0f, -14f),
                name,
                DesignTokens.TextHi,
                HudDraw.NameSize,
                font: UiFonts.Semi
            );
    }

    // Several sides have a base there: drawn as a front line.
    private bool IsContested(uint sectorId) => _holders.TryGetValue(sectorId, out byte holder) && holder == Contested;

    // Fill `arr` with the four points of a 45°-rotated square (diamond) of "radius" r at p.
    private static void DiamondPoints(Vector2 p, float r, Vector2[] arr)
    {
        arr[0] = p + new Vector2(0f, -r);
        arr[1] = p + new Vector2(r, 0f);
        arr[2] = p + new Vector2(0f, r);
        arr[3] = p + new Vector2(-r, 0f);
    }

    // The current _diamond closed back to its first point, for a DrawPolyline outline.
    private Vector2[] ClosedDiamond()
    {
        _diamond.CopyTo(_diamondClosed, 0);
        _diamondClosed[4] = _diamond[0];
        return _diamondClosed;
    }
}
