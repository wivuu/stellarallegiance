using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// The DRAWING half of the flight-HUD contact markers, split out of TargetMarkers: every
// immediate-mode primitive a marker is made of — icons (MarkerIcons), bracket reticles, lock/health arcs,
// damage bars, edge-clamped off-screen arrows, captions and warning banners — plus the world→screen
// projection each one is anchored by.
//
// TargetMarkers keeps the per-frame half (which contacts to show, the Tab focus, fog gating, the
// marker cap) and calls in here to render them. Nothing in here reads simulation, net or selection
// state: each method is a pure function of a screen point (or a world point plus the camera that
// projects it) and a style. Marker GEOMETRY sizes and the palette that is pure decoration live here
// with the shapes they define; an entity's IDENTITY colour (team tint, focus tint, aleph/rock
// chrome) is chosen by the caller and passed in.
internal sealed class MarkerDraw
{
    private const float FocusHalf = 16f; // focused lock-bracket half-extent (px)
    private const float ArrowSize = 7.5f; // off-screen arrow half-extent (px)
    private const float ArrowAlpha = 0.5f; // of the arrow beside an icon, so that the icon stands out
    private const float EdgeMargin = ArrowSize; // off-screen arrow inset from viewport edge (px): its tip touches it
    private const float LeadRadius = 13f; // lead-indicator circle radius (px)
    private const float AimRadius = 8f; // aim-reticle gunsight radius (px)

    // Half the size of an icon (px). Internal: the rock-caption pass in TargetMarkers hangs its label off
    // the same offset, so the two must read one constant.
    internal const float IconSize = 9f;
    private const float IconInset = ArrowSize * 0.5f + IconSize + 4f; // of the icon beside an off-screen arrow

    // Fog last-known ghost contact opacity — dim enough to read as memory, not a live marker.
    private const float GhostAlpha = 0.32f;

    // The condition bars: shield over armor, under a focused target's name or over a damaged base.
    private const float BarWidth = 44f;
    private const float BaseBarWidth = 64f;
    private const float BaseBarYOffset = 22f; // the armor bar this many px above the base's center

    private static readonly Color LeadColor = DesignTokens.Ok;
    private static readonly Color AimColor = DesignTokens.TextHi;

    // Rock-class glyph tints: gameplay IDENTITY read off streamed rock data, echoing the 3D
    // material families — deliberately NOT chrome tokens (same rule as Faction0/Faction1).
    private static readonly Color RockHelium3 = new(0.45f, 0.85f, 0.95f); // bright cyan — the valuable one
    private static readonly Color RockUranium = new(0.95f, 0.45f, 0.25f); // orange-red — hazard
    private static readonly Color RockSilicon = new(0.65f, 0.85f, 0.60f); // pale green
    private static readonly Color RockCarbonaceous = new(0.55f, 0.68f, 0.90f); // cool blue

    // The He3 glyph's specular sparkle. A near-white highlight, not a text tier.
    private static readonly Color GlyphHighlight = new(1f, 1f, 1f, 0.85f);

    private static readonly Color WaypointColor = DesignTokens.TextHi;

    // The overlay every primitive draws onto (the TargetMarkers Control).
    private readonly CanvasItem _ci;

    // Reusable scratch arrays for DrawColoredPolygon — Godot copies on call so sequential
    // reuse is safe. Eliminates per-draw allocation for every rock glyph drawn.
    private readonly Vector2[] _poly4 = new Vector2[4];
    private readonly Vector2[] _poly6 = new Vector2[6];

    public MarkerDraw(CanvasItem ci)
    {
        _ci = ci;
        ci.TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmaps; // for the icons
    }

    // ---- projection ---------------------------------------------------------------------------

    // Project a world position for a marker that only draws while its anchor is ON SCREEN (the
    // captions, bars and arcs below): false when the point is behind the camera or its projection
    // falls outside the viewport — exactly the gate each of those draws applied inline before.
    private static bool TryProject(Camera3D cam, Vector3 worldPos, Vector2 view, out Vector2 sp)
    {
        if (cam.IsPositionBehind(worldPos))
        {
            sp = Vector2.Zero;
            return false;
        }
        sp = cam.UnprojectPosition(worldPos);
        return new Rect2(Vector2.Zero, view).HasPoint(sp);
    }

    // The EdgeMargin-inset viewport rect: inside it a marker draws in place, outside it clamps to
    // the edge as an arrow.
    private static Rect2 OnScreenRect(Vector2 view) => new Rect2(Vector2.Zero, view).Grow(-EdgeMargin);

    // Clamp an off-screen (or behind-camera) marker to the inset viewport edge: given the
    // marker's projected screen point `sp` (already un-mirrored for behind-camera points via
    // center*2 - sp) and the viewport size, return the point on the EdgeMargin-inset rectangle
    // edge along the ray from center, and the outward unit direction along that ray. Shared by
    // every edge indicator — live entities, the incoming-missile threat arrow, and fog ghosts —
    // so they all pin to the same border. Thin wrapper over UiDraw.ClampToEdge (the canonical
    // math, also used by SectorOverview's rock-order glyph) that binds EdgeMargin and keeps the
    // `out dir` shape the callers here are written against.
    private static Vector2 ClampToEdge(Vector2 sp, Vector2 view, out Vector2 dir)
    {
        (Vector2 edge, dir) = UiDraw.ClampToEdge(sp, view, EdgeMargin);
        return edge;
    }

    // ---- entity markers -----------------------------------------------------------------------

    // Draw one entity marker. On screen: enemies get a corner bracket + icon (focus =
    // larger/brighter); friendlies/bases get a subtle, dimmer icon. Off screen or
    // behind the camera: an edge-clamped icon + an arrow pointing the way to turn — unless
    // hideOffScreen is set, in which case an off-screen entity draws nothing (used to keep distant
    // friendly probes from crowding the screen edges while still marking them when in view).
    public void Entity(
        Camera3D cam,
        Vector2 size,
        Vector3 worldPos,
        Texture2D icon,
        Color color,
        bool focused,
        bool friendly,
        string label = "",
        bool hideOffScreen = false,
        bool labelAbove = false
    )
    {
        Vector2 center = size * 0.5f;

        bool behind = cam.IsPositionBehind(worldPos);
        Vector2 sp = cam.UnprojectPosition(worldPos);
        // A point behind the camera unprojects mirrored about the center; flip it back
        // so the edge arrow points to the correct side.
        if (behind)
            sp = center * 2f - sp;

        bool onScreen = !behind && OnScreenRect(size).HasPoint(sp);

        if (onScreen)
        {
            if (friendly)
            {
                // Subtle teammate / base marker: dimmer and small so it never competes with
                // the enemy reticles or clutters the view.
                MarkerIcons.Draw(_ci, icon, sp, IconSize * 0.9f, new Color(color, 0.65f));
                if (label.Length > 0 && labelAbove)
                    CenteredText(sp, -IconSize * 1.15f - 7f, label, color); // as over a waypoint
                else if (label.Length > 0)
                    EntityLabel(sp, IconSize * 0.9f, color, label);
            }
            else
            {
                // Enemy on screen: the same icon as the off-screen indicator so the
                // marker reads identically whether it's at the edge or in view. The focused
                // target is enlarged, recolored, and wrapped in a lock bracket (there's no
                // edge arrow on screen to set it apart otherwise).
                MarkerIcons.Draw(_ci, icon, sp, focused ? IconSize * 1.15f : IconSize, color);
                if (focused)
                    Bracket(sp, FocusHalf, color, 2.5f);
            }
            return;
        }

        if (hideOffScreen)
            return; // off screen and suppressed (e.g. a distant friendly probe) — no edge marker

        // Off screen: clamp the marker to the inset viewport edge along the ray from center,
        // draw the icon there and an arrow just outside it pointing outward.
        Vector2 edge = ClampToEdge(sp, size, out Vector2 dir);
        float iconSize = focused ? IconSize * 1.15f : IconSize;
        Vector2 iconPos = edge - dir * IconInset;
        MarkerIcons.Draw(_ci, icon, iconPos, iconSize, color);
        Arrow(edge, dir, new Color(color, ArrowAlpha));
        if (label.Length > 0)
            EntityLabel(iconPos, iconSize, color, label, onLeft: dir.X > 0.3f); // away from the arrow
    }

    // One fog last-known ghost contact: a dim, low-alpha icon at the remembered position,
    // wrapped in a faint hollow ring so it reads as a stale contact rather than a live enemy
    // marker. On screen it sits at the remembered position; off screen (or behind the camera) it
    // clamps to the viewport edge with an arrow pointing the way to the last-known contact — the
    // same edge treatment as a live entity, but dimmed to read as memory (never a bracket or lead —
    // a ghost isn't something to chase or lock).
    public void GhostMarker(Camera3D cam, Vector2 view, Vector3 worldPos, Texture2D icon, Color teamColor)
    {
        Vector2 center = view * 0.5f;
        bool behind = cam.IsPositionBehind(worldPos);
        Vector2 sp = cam.UnprojectPosition(worldPos);
        // A point behind the camera unprojects mirrored about the center; flip it back so the
        // edge marker pins to the correct side.
        if (behind)
            sp = center * 2f - sp;
        Color c = new(teamColor, GhostAlpha);

        if (!behind && OnScreenRect(view).HasPoint(sp))
        {
            MarkerIcons.Draw(_ci, icon, sp, IconSize * 0.9f, c);
            // Faint hollow ring: the "last-known contact" cue that sets a ghost apart from a live
            // (but dim) friendly/base icon.
            _ci.DrawArc(sp, IconSize * 1.5f, 0f, Mathf.Tau, 16, new Color(teamColor, GhostAlpha * 0.7f), 1f, true);
            return;
        }

        // Off screen: clamp to the inset viewport edge, draw the dim icon there and an
        // arrow pointing outward — the reduced alpha (GhostAlpha) keeps it reading as a
        // remembered contact, not a live threat.
        Vector2 edge = ClampToEdge(sp, view, out Vector2 dir);
        MarkerIcons.Draw(_ci, icon, edge - dir * IconInset, IconSize * 0.9f, c);
        Arrow(edge, dir, c);
    }

    // A fog stale-memory base marker: its icon, dim and grayish with a cross through it, so a destroyed-but-remembered
    // station reads as wreckage. On-screen only — a wreck needs no chase arrow. Skipped if behind the camera.
    public void StaleBase(Camera3D cam, Vector2 view, Vector3 worldPos, Texture2D icon, Color teamColor)
    {
        if (!TryProject(cam, worldPos, view, out Vector2 sp))
            return;

        // Desaturate the team colour toward the dim text token and drop the alpha — a faded memory.
        Color c = new(teamColor.Lerp(DesignTokens.TextDim, 0.5f), 0.5f);
        MarkerIcons.Draw(_ci, icon, sp, IconSize, c);
        _ci.DrawLine(sp + new Vector2(-IconSize, -IconSize), sp + new Vector2(IconSize, IconSize), c, 1.5f, true);
        _ci.DrawLine(sp + new Vector2(-IconSize, IconSize), sp + new Vector2(IconSize, -IconSize), c, 1.5f, true);
    }

    // A damaged base's armor in blocks over it, and its shield above that if it has one (`shield` >= 0). Drawn in 2D, so
    // the station never hides it.
    public void BaseHealthBar(Camera3D cam, Vector2 view, Vector3 worldPos, float frac, float shield)
    {
        if (TryProject(cam, worldPos, view, out Vector2 sp))
            Condition(sp - new Vector2(0f, BaseBarYOffset + 5f), BaseBarWidth, frac, shield >= 0f ? shield : null);
    }

    // The two bars, the upper one's top edge centered on `at`.
    private void Condition(Vector2 at, float width, float armor, float? shield)
    {
        var bar = new Rect2(at - new Vector2(width * 0.5f, 0f), new Vector2(width, 2f));
        if (shield is { } s)
            HudDraw.Bar(_ci, bar, s, DesignTokens.GaugeShield);
        bar.Position += new Vector2(0f, 5f);
        bar.Size = new Vector2(width, 3f);
        HudDraw.BarBlocks(_ci, bar, armor, HudDraw.Armor(armor));
    }

    // Our missile lock around the focused target: it grows clockwise from the top while the lock builds, then stands as
    // a full ring with a word. `progress` is 0..100.
    public void LockRing(Camera3D cam, Vector3 worldPos, bool locked, int progress)
    {
        if (cam.IsPositionBehind(worldPos))
            return;
        Vector2 sp = cam.UnprojectPosition(worldPos);
        float r = FocusHalf + 7f;
        const float top = -Mathf.Pi * 0.5f;
        float sweep = locked ? Mathf.Tau : Mathf.Clamp(progress / 100f, 0f, 1f) * Mathf.Tau;
        _ci.DrawArc(sp, r, top, top + sweep, 32, DesignTokens.Warn, locked ? 2.5f : 2f, true);
        if (locked)
            CenteredText(sp, -r - 6f, "Locked", DesignTokens.Warn);
    }

    // The navigation waypoint: a hollow cyan (chrome) diamond with a center dot at the dropped
    // point. On screen it sits at the point; off screen (or behind the camera) it clamps to the
    // viewport edge with an arrow pointing the way — the same edge treatment as live entities.
    // Distinct from the enemy-red brackets and the amber focus chrome so a nav destination never
    // reads as a threat.
    public void WaypointMarker(Camera3D cam, Vector2 view, Vector3 worldPos, string tag = "Waypoint")
    {
        Vector2 center = view * 0.5f;
        bool behind = cam.IsPositionBehind(worldPos);
        Vector2 sp = cam.UnprojectPosition(worldPos);
        if (behind)
            sp = center * 2f - sp;

        if (!behind && OnScreenRect(view).HasPoint(sp))
        {
            float r = IconSize * 1.15f;
            UiDraw.HollowDiamondMarker(_ci, sp, r, WaypointColor, "", UiFonts.Regular, HudDraw.TagSize);
            CenteredText(sp, -r - 7f, tag, WaypointColor);
            return;
        }

        Vector2 edge = ClampToEdge(sp, view, out Vector2 dir);
        Arrow(edge, dir, WaypointColor);
    }

    // What a teammate's call is about: a ring that closes in on it once and then stays, with the caller's name.
    public void CallMarker(Camera3D cam, Vector2 view, Vector3 worldPos, string caller, float age, Color color)
    {
        if (!TryProject(cam, worldPos, view, out Vector2 sp))
        {
            EdgeArrowTo(cam, view, worldPos, color);
            return;
        }
        float closing = Mathf.Max(0f, 1f - age / 0.5f);
        _ci.DrawArc(sp, FocusHalf + 8f + closing * 40f, 0f, Mathf.Tau, 40, color, 1.75f, true);
        CenteredText(sp, -FocusHalf - 15f, caller, color);
    }

    // An edge-clamped arrow pointing at a world point, reusing the off-screen clamp path — it points
    // the way to turn even when the point is on screen (a threat indicator, not just an off-screen
    // marker). Used by the incoming-missile warning.
    public void EdgeArrowTo(Camera3D cam, Vector2 view, Vector3 worldPos, Color color)
    {
        Vector2 center = view * 0.5f;
        bool behind = cam.IsPositionBehind(worldPos);
        Vector2 sp = cam.UnprojectPosition(worldPos);
        if (behind)
            sp = center * 2f - sp;
        Vector2 edge = ClampToEdge(sp, view, out Vector2 dir);
        Arrow(edge, dir, color);
    }

    // ---- tags and captions --------------------------------------------------------------------

    // Under the focused target: what it is and how far (both optional), and its condition once it is hurt. Only while it
    // is on screen; the edge arrow points the way otherwise.
    public void FocusTag(
        Camera3D cam,
        Vector2 view,
        Vector3 worldPos,
        string name,
        Color nameColor,
        float? range,
        float? armor = null,
        float? shield = null
    )
    {
        if (!TryProject(cam, worldPos, view, out Vector2 sp))
            return;
        const int size = HudDraw.SmallSize;
        const float gap = 6f;
        string far = range is { } u ? $"{u:N0} u" : "";
        float nameW = name.Length > 0 ? HudDraw.Width(name, size, UiFonts.Semi) : 0f;
        float width = nameW + (nameW > 0f && far.Length > 0 ? gap : 0f) + HudDraw.Width(far, size);
        Vector2 pen = sp + new Vector2(-width * 0.5f, FocusHalf + 19f);
        HudDraw.Text(_ci, pen, name, nameColor, size, font: UiFonts.Semi);
        HudDraw.Text(_ci, pen + new Vector2(width, 0f), far, DesignTokens.TextHi, size, HorizontalAlignment.Right);
        if (armor is { } a && (a < 1f || shield < 1f))
            Condition(sp + new Vector2(0f, FocusHalf + 25f), BarWidth, a, shield);
    }

    // What a ship is, just below its glyph, in its side's pale color. Nothing for an empty text (pods).
    public void TypeLabel(Camera3D cam, Vector2 view, Vector3 worldPos, string text, Color color)
    {
        if (text.Length == 0)
            return;
        if (!TryProject(cam, worldPos, view, out Vector2 sp))
            return;
        CenteredText(sp, IconSize + 12f, text, color);
    }

    // A focused rock's resource under its range, with the mark its class has in the other rock labels.
    public void RockDetail(Camera3D cam, Vector2 view, Vector3 worldPos, string label, byte rockClass)
    {
        if (!TryProject(cam, worldPos, view, out Vector2 sp))
            return;
        const float rg = 4.5f;
        float w = CenteredText(sp, FocusHalf + 34f, label, DesignTokens.Text2);
        RockGlyph(sp + new Vector2(-w * 0.5f - rg - 5f, FocusHalf + 30f), rockClass, rg, RockGlyphColor(rockClass));
    }

    // One line centered on `sp`, `dy` px below it. Returns its width, so a caller can hang a glyph off its left edge.
    public float CenteredText(Vector2 sp, float dy, string text, Color color) =>
        HudDraw.Text(_ci, sp + new Vector2(0f, dy), text, color, HudDraw.TagSize, HorizontalAlignment.Center);

    // A name beside an entity's glyph, such as the sector a warp gate leads to.
    private void EntityLabel(Vector2 p, float r, Color color, string label, bool onLeft = false)
    {
        var align = onLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        HudDraw.Text(_ci, p + new Vector2(onLeft ? -r - 6f : r + 6f, 4f), label, color, HudDraw.TagSize, align);
    }

    // ---- glyphs and reticles ------------------------------------------------------------------

    // A small distinctive vector icon for each of the four "special" resource classes, drawn beside a
    // rock's HUD label so the valuable rocks read at a glance. Shapes are chosen to stay distinct from
    // each other AND from the icons of ships; commons (Regolith) draw nothing. Tinted
    // to echo each rock's material family (RockGlyphColor). Reuses the preallocated _poly* scratch —
    // allocates nothing per frame.
    public void RockGlyph(Vector2 center, byte rockClass, float r, Color color)
    {
        switch ((RockClass)rockClass)
        {
            case RockClass.Helium3:
                // THE valuable one: a bright filled crystalline diamond (rotated, slightly narrow) with a
                // tiny sparkle dot — solid, so it never reads as the probe's hollow diamond.
                _poly4[0] = center + new Vector2(0f, -r);
                _poly4[1] = center + new Vector2(r * 0.72f, 0f);
                _poly4[2] = center + new Vector2(0f, r);
                _poly4[3] = center + new Vector2(-r * 0.72f, 0f);
                _ci.DrawColoredPolygon(_poly4, color);
                _ci.DrawCircle(center + new Vector2(0f, -r * 0.28f), r * 0.22f, GlyphHighlight);
                break;
            case RockClass.Uranium:
                // Radiation trefoil: three filled blades at 120° around a hot center dot — a hazard read,
                // distinct from the scout's single upright triangle.
                for (int i = 0; i < 3; i++)
                {
                    float a = -Mathf.Pi / 2f + i * Mathf.Tau / 3f;
                    _ci.DrawCircle(center + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r * 0.68f, r * 0.42f, color);
                }
                _ci.DrawCircle(center, r * 0.3f, color);
                break;
            case RockClass.Silicon:
                // Faceted crystal: a tall pointy-top hexagon (a standing gem), distinct from the bomber's
                // flat regular hexagon by both proportion and its pale tint.
                for (int i = 0; i < 6; i++)
                {
                    float a = -Mathf.Pi / 2f + i * Mathf.Tau / 6f;
                    _poly6[i] = center + new Vector2(Mathf.Cos(a) * r * 0.68f, Mathf.Sin(a) * r);
                }
                _ci.DrawColoredPolygon(_poly6, color);
                break;
            case RockClass.Carbonaceous:
                // Rubble pile: a lumpy blob — a main disc with two smaller overlapping lobes — distinct
                // from a clean single circle.
                _ci.DrawCircle(center, r * 0.72f, color);
                _ci.DrawCircle(center + new Vector2(-r * 0.55f, r * 0.28f), r * 0.4f, color);
                _ci.DrawCircle(center + new Vector2(r * 0.5f, -r * 0.35f), r * 0.34f, color);
                break;
        }
    }

    // Material-family tint for each special rock's HUD glyph so the icon echoes the 3D material look.
    public static Color RockGlyphColor(byte cls) =>
        (RockClass)cls switch
        {
            RockClass.Helium3 => RockHelium3,
            RockClass.Uranium => RockUranium,
            RockClass.Silicon => RockSilicon,
            RockClass.Carbonaceous => RockCarbonaceous,
            _ => DesignTokens.Text2,
        };

    // A rounded four-corner bracket reticle centered on p: four short arcs at the diagonal corners
    // (with gaps at the cardinal directions, where the ticks/lead/tag sit). Drawn on a circle of
    // radius h so the reticle is curved and concentric with the target's health arc — the rounded
    // corners echo the gauge arcs instead of clashing with a square four-corner bracket.
    private void Bracket(Vector2 p, float h, Color color, float width)
    {
        const float span = 26f * (Mathf.Pi / 180f); // half-angle each corner arc extends around its diagonal
        // Godot angles: 0° = +X (right), 90° = down. The corners sit on the four diagonals.
        for (int i = 0; i < 4; i++)
        {
            float mid = Mathf.Pi * 0.25f + i * Mathf.Pi * 0.5f; // 45°, 135°, 225°, 315°
            _ci.DrawArc(p, h, mid - span, mid + span, 10, color, width, true);
        }
    }

    // A gunsight at p marking the firing line: a ring with four short spokes and a
    // center dot, so it reads clearly against ships and the lead circle. `tint` overrides the pale
    // color for a state the line itself is in — a crew gunner pushing their mount against its arc
    // edge turns it Warn, which is the ONE way their reticle differs from a pilot's.
    public void AimReticle(Vector2 p, Color? tint = null)
    {
        Color c = tint ?? AimColor;
        _ci.DrawArc(p, AimRadius, 0f, Mathf.Tau, 24, c, 1.5f, true);
        float inner = AimRadius + 1f;
        float outer = AimRadius + 5f;
        _ci.DrawLine(p + new Vector2(-outer, 0f), p + new Vector2(-inner, 0f), c, 1.5f, true);
        _ci.DrawLine(p + new Vector2(outer, 0f), p + new Vector2(inner, 0f), c, 1.5f, true);
        _ci.DrawLine(p + new Vector2(0f, -outer), p + new Vector2(0f, -inner), c, 1.5f, true);
        _ci.DrawLine(p + new Vector2(0f, outer), p + new Vector2(0f, inner), c, 1.5f, true);
        _ci.DrawCircle(p, 1.5f, c);
    }

    // Where to aim to hit the focused target: a dashed line from its marker (null if that is behind the camera) to a
    // ringed crosshair.
    public void LeadIndicator(Vector2? target, Vector2 lp)
    {
        if (target is Vector2 tp)
            DashedLine(tp, lp, new Color(LeadColor, 0.5f), 1f, 5f, 4f);
        _ci.DrawArc(lp, LeadRadius, 0f, Mathf.Tau, 28, new Color(DesignTokens.Void, 0.35f), 4f, true);
        _ci.DrawArc(lp, LeadRadius, 0f, Mathf.Tau, 28, LeadColor, 1.5f, true);
        float c = LeadRadius * 0.6f;
        _ci.DrawLine(lp + new Vector2(-c, 0f), lp + new Vector2(c, 0f), LeadColor, 1f, true);
        _ci.DrawLine(lp + new Vector2(0f, -c), lp + new Vector2(0f, c), LeadColor, 1f, true);
    }

    // A filled triangle at p pointing along dir (unit). Thin wrapper over UiDraw.DrawEdgeArrow that
    // binds the marker arrow size.
    private void Arrow(Vector2 p, Vector2 dir, Color color) => UiDraw.DrawEdgeArrow(_ci, p, dir, ArrowSize, color);

    // A dashed line from a to b (Godot's own DrawDashedLine measures its dashes differently): march
    // the segment in `dash`-long strokes separated by `gap`, clipping the final stroke to the endpoint.
    private void DashedLine(Vector2 a, Vector2 b, Color color, float width, float dash, float gap)
    {
        Vector2 delta = b - a;
        float len = delta.Length();
        if (len < 0.01f)
            return;
        Vector2 dir = delta / len;
        float step = dash + gap;
        for (float t = 0f; t < len; t += step)
        {
            Vector2 s = a + dir * t;
            Vector2 e = a + dir * Mathf.Min(t + dash, len);
            _ci.DrawLine(s, e, color, width, true);
        }
    }
}
