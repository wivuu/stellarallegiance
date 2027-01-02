# Stellar Allegiance — UI Design System

One source of truth for how the game looks, in flight and in the menus. **Build all in-game UI from these tokens and
components**; never hardcode colors, fonts, or sizes inline.

- **Code:** `client/scripts/ui/` (namespace `StellarAllegiance.Ui`)
- **Live gallery:** `client/scenes/UiShowcase.tscn`: press **F9** in-game, or boot with `--ui-showcase`. If you add
  or change a component, show it there.
- **Drawn designs:** two Claude Design canvases, "Allegiance Interface Redesign" (its "Modern" menus) and "Allegiance
  HUD Redesign"; the links are in issue #180.

## The look

- **Text on dark, thin lines.** No boxes around things, no brackets, no glow, no cut corners. A panel only where text
  needs one to be readable.
- **Regular weight, sentence case.** Size tells what matters, not capitals or bold. Whole words, plain ones: "Waiting
  for Lumen", not "AWAITING PILOTS".
- **Color is a small mark.** Amber (`Warn`) needs the player, red (`Danger`) is harm or can't be undone, green (`Ok`)
  is good news, blue, red, gold, violet, green and magenta are the teams. What is chosen, on, or filled is pale like the text.
- **It must read as a game,** not as a website: no cards, no navigation bar, no side sheets. And nothing is loud.
- **A 3D scene is only a backdrop,** dimmed enough for the text on it.
- Every screen fits **1600×900**.

## Foundations

### Palette (`DesignTokens`)

| Token | Value | Use |
|-------|-------|-----|
| `TextHi` | `#E9EDF0` | names, numbers, what matters now |
| `TextIdle` | `#D3DADF` | something you can press |
| `Text2` | `#B4BEC5` | captions, units, column heads |
| `TextDim` | `#8B959D` | cannot be used now |
| `Void` | `#0B0E12` | the background, the dark edge of text, soft gradients |
| `Panel` / `PanelDeep` / `Well` | `#12171D` / `#0E1217` / `#080A0D` | on the background / a dialog / darker than the background |
| `PanelFill` / `PanelSolid` | `Void` at .60 / .88 | over a scene that may show through / where text must stay readable |
| `Scrim` | `Void` at .78 | behind a dialog |
| `BorderLo` / `BorderHi` / `BorderMid` | `TextHi` at .10 / .22 / .40 | between rows / under a heading / under a field you can type in |
| `Accent` | `TextHi` | what is on, chosen or filled |
| `Hover` / `Selected` | `TextHi` at .08 / .16 | behind what the mouse is on / behind the chosen one |
| `Ok` / `Warn` / `Danger` | `#ACDCC1` / `#EBC888` / `#F39A85` | good news / this needs you / harm |
| `GaugeArmor` / `GaugeArmorLow` / `GaugeCritical` | `#86C9A2` / `#E3B871` / `#EE8B78` | armor; from 50% down; from 25% down (fuel at 25%, energy at 10% too) |
| `GaugeShield` / `GaugeFuel` / `GaugeAmmo` / `GaugeEnergy` | `#74C5D6` / `#D9A06F` / `#B9D2E6` / `#ABA6E3` | one each; thrust shares fuel's |
| `GaugeTrack` / `GaugeBlockOff` | `TextHi` at .28 / .20 | the empty part of a smooth gauge / of blocks |
| `Faction(0..5)` | blue `(.30,.55,1)`, red `(1,.40,.34)`, `#FFE140`, `#D68CFF`, `#9BE88A`, `#E03BAE` | the teams' marks, blips and trails |
| `FactionText(0..5)` | `#A9C6EC`, `#F0B0A1`, `#F2E3A2`, `#DFC4F2`, `#C3E6B9`, `#EBA6D3` | names in team color |

**Team identity is always `Faction` or `FactionText`,** and nothing else is colored like them. The six differ in
lightness too, for the color-blind; the other two pairs in the settings bring their own four.

### Type (`UiFonts`, `UiKit.TextStyle`)

- **Saira** for everything, in four weights: `Light` 300 (large names and numbers), `Regular` 400, `Medium` 500 (names
  in lists), `Semi` 600 (names over the flight view). All digits are equally wide, so a changing number doesn't shift
  its neighbors. It is one variable TTF in `client/assets/fonts/`; the weights are `FontVariation`s.
- Styles: `Display` 40 light · `Hero` 27 · `Title` 21 · `Name` 17 medium · `Body` 16 · `Data` 15 · `Label` 14 ·
  `Caption` 13 · `Micro` 12. The last three are `Text2` by default. Nothing new below 12.
- In flight the sizes are the constants in `HudDraw`: numbers and warnings 17, names 15, text 13, small 12, tags at
  markers 11.
- Build labels with `UiKit.MakeLabel(text, TextStyle, color?)`, not with font overrides by hand.
- **Symbols:** Saira has none. The menus' own are vector pictures (`UiIcons`), those over ships and stations
  `MarkerIcons`. The `glyph:` of hulls and cargo comes from JetBrains Mono or the system's fonts; one that is new to
  the UI goes into `UiFonts.Symbols`, so that it is loaded behind the menus.
- `UiKit.Tint(alpha)` / `UiKit.TintFull` are the named ends of the "dim a subtree with `Modulate`" idiom.

## In flight

The flight HUD lies over a live scene, so it has even less than the menus:

- **No frames or plates.** Text has a dark edge (`HudDraw.Text`), and `HudShade` darkens the corners a
  little, and the top and bottom center only while there is text.
- **A gauge has its own muted color;** everything else is pale, amber or red as in the menus. Gauges have
  no dark outline or backing; only HUD text has a dark edge.
- **Units** are `u` and `u/s`. Armor and shield are percent.
- **Blocks or smooth:** what is used up (armor, fuel, ammo, ore) is drawn in 10 blocks; what flows (shield, energy,
  thrust) is smooth.
- Draw with `HudDraw` and place with `HudLayout`, where every part has its own place:

| Place | What |
|-------|------|
| Top left | FPS and ping, below them our order |
| Top center | chat, its entry right under it; below that up to 3 warnings (`HudAlerts`) |
| Top right | the `GunnerStrip`, below it the collision fault alert |
| Center | the crosshair, the ring around it, a ripcord's countdown inside |
| Under the ring | one short note that fades: `HudAlerts.Say(…)` |
| Bottom left / center / right | sector map / target display / weapons |

The layout is drawn for 1920×1080. On a smaller canvas, down to 1600×900, the ring and the target display shrink
(`HudLayout.Fit`) and fewer chat lines show; text keeps its size.

## Components

Hybrid pattern: **static factories** (`UiKit`) for stock controls + styling; **Control
subclasses** for anything needing custom `_Draw` or per-frame state.

- **Screens** are split in two: a passive view that is told what to show (`MatchBrowser`, `MatchLobby`, with a record of
  data and events or an interface of actions), and the node that has the connection and feeds it (`ServerLobbyOverlay`,
  `Lobby`). So the gallery can show a screen with made-up data.
- **Buttons** — `FlatButton`, made with `UiKit.MakeButton(text, onPressed, variant)`: plain text with a soft plate under
  the mouse. `Primary` has a thin frame and is the one thing to do on a screen; `Danger` is red text; `Ghost` is dimmer;
  `Icon` is a square for a symbol. `Selected` for tabs and toggles, `Keys` puts a key cap in front, `Symbol` a picture.
  It clicks by itself.
- **Lists** (`Lists.cs`) — `ListRow` (a thin line above, `Picked` and `Opened`), `SortHeader` (column heads that sort),
  `SearchField`, `Choice` (one of a few), `Dot` (a small mark in a state's color).
- **Dialogs** — derive from `Dialog`: the screen dims, a title, rows in `Body`, `AddField`, `AddFoot` with the main
  button on Enter; Esc, the cross and a click beside it close it. `DirectConnectDialog`, `PasswordDialog`, `MapDialog`.
- **Star chart** (`StarChart.cs`) — a map as an old sky chart: `StarChart` alone, or `ChartView` with the legend and the
  scale. Each sector has its size, its sky's tint, its dust as hatching and its asteroids as dots, and the gates are
  where they lead. A home sector has a second ring in its team's color. **Where in it the garrison stands is secret** and
  isn't sent before a match. Feed it a `ChartMap` (from a listing, the map catalog or the running match).
- **Controls** (`UiKit`) — `MakeCheckbox` and `MakeSegmented`, whose `SegmentedRow` the hangar's pages are: `Select(idx)`
  drives it from code (restyle + callback, no click sound).
- **Panels over the game** — derive from `SidePanel`: text on a soft dark fade that slides in from the left or the right
  while the game runs on. One at a time; its own key or Esc closes it. The mouse is free while it is open and the ship
  keeps answering the keyboard; a click on the game takes the mouse back to flying and leaves the panel up. Investment
  and the pilots come from the right, the state of the game, the Esc menu and the key card from the left.
- **Settings** (`SettingsDialog`) — the whole screen: pages at the left (Q and E turn them), a row per setting
  (`SettingRow`: `StepRow` for one of a few values, `RangeRow` for a scale), and at the right a sample of the flight HUD and
  the chat that follows every change (`HudPreview`). A change counts at once and each row remembers what it was, so Cancel
  can put it back. A new setting is one more row, with what it does as a note under its name.
- **Key card** (`KeyCard`, F1) — the keyboard with what each key does, then the mouse, the command map and the gamepad. Drawn
  from `InputBindings`: a new action needs its `Short` word there, a key that can't be changed a line in `Fixed`.
- **KeybindRow** — one control and its keys in the settings' key list; a click on the keys makes it listen for a new one.
  Reads and writes through `InputBindings`.
- **Surfaces** — `SoftPanel` (a dark plate with a hairline edge), `SectionPanel` (a caption and a line above rows),
  `InsetWell`, `LineDivider`.
- **Data & feedback** — `StatusPill` (optional pulse), `AlertBox`, `StatReadout` (a figure under its name, and below it what it is
  made of and, in amber, what is wrong with it: "Ship 400, load 1,000  500 short"), `TeamBar` (one figure of both sides over a
  line shared out between them, with a mark where a side has won), `SidesTable` (a line of figures for each of more than two
  sides; one that is out is dim).
- **Connect feedback** — `LinkRadar` (rotating dashed radar ring with centred link %),
  `ProgressSweepBar` (continuous fill + sweeping highlight while indeterminate).
- **Hangar** (`ShipLoadout`) — three pages on one frame, Q and E turn them. **Hangar:** the ships to fly along the top
  (`ShipCarousel` of `ShipTile`s; a click, its arrows, the left and right keys and the number keys pick), the picked one
  in the room at the right with its statistics under it, and between it and the map two lists side by side: all its slots
  (`SlotRow`, one line each, and `CargoRow` for supplies) and all that fits the picked slot (`PartRow`). Guns, missiles and
  turret stations are lists of their own, counted by themselves (G1, M1, T1, and E1 for equipment); on the ship a gun mount
  is a dot, a missile mount a triangle and a station a diamond, with the same tags. Say "gun" or "missile", not "weapon
  slot". Pointing at a row in either list shows all about the part in a `PartTip`: its picture, where it goes, what it is
  good for, and its figures. In "What fits here" it also tries the part on: each figure has its difference to the part that
  is in (`Ok` better, `Danger` worse, `Text2` the pilot's call), and the ship's statistics (`StatLine`) show the ship with
  it; the white tick stays on the factory ship. A spare is compared with the mounted part that does its job. A click mounts.
  The tip stands right beside the row it is about and lets the mouse through. Beside a slot it covers "What fits here", so
  a click on the slot puts it away; beside a part to try on it stays above the statistics, which show the ship with it. The
  lists are only written anew when they change, or the tip would close under the mouse. A row in "What fits here" has the
  two figures that matter most for its kind, short enough never to be cut, with the payload (for a spare, the weight) beside
  the name. Too much payload shows in red at the bottom, and the launch button says so. For a spare slot the list ends with
  a line that opens the parts for other ships, by kind, each with the ships it fits; packed, one says "For others". A
  captured part, which the side can't make, says "Captured" in `Warn` in that place. What a
  side can't have yet is left out, not greyed. **Build** and **Research** are the next entry. The map and the bases stand at the left throughout (`CommandSidebar`), with the
  teammates' ships that have a turret to take. The rows never take the keyboard: Enter opens the chat there.
- **Building and research** (`InvestmentView`) — a list with filters, and all about the picked entry: price, what it needs,
  what it opens, and the button. The same in the hangar and, narrower, in the panel over the flight view
  (`InvestmentPanel`). `Investments` reads what there is from the game. Each entry shows what kind of thing it is
  (`InvestmentLook`): the model of the ship, part or base it brings, and an icon for what has none, like a better yield.
- **Pictures of parts** (`PartPicture`) — parts have a painting with a transparent background, in
  `client/assets/part-pictures/`, named like the model. Ships, bases and parts without one show a still picture of
  their 3D model, photographed once and kept.
- **Gunner strip** (`GunnerStrip`) — plain text at the top right that a crew gunner sees while riding a captain's turret
  station: whose ship, which turret and gun, the keys; `SetMock(…)` renders it standalone in the gallery.
- **Hangar backdrop** — on the Hangar page the 3D room (`LoadoutPreview`) fills the screen behind the bars
  and columns. `HangarShade` darkens it there so that text stays readable, and leaves the gap
  clear where the ship is; it finds that gap by itself, and so does the picture, which moves so that the
  ship stands in it. Text over the clear part uses `Text2` or brighter. While the room
  loads, its place is dark (`Void`) and the rest of the screen already works; then it fades in. At a Shipyard
  or Drydock the ship is out in the yard, seen through an outside camera (`ShipyardView`): `CameraFeed` bends
  the picture's edges and adds a little grain, and the camera's name is in the gap's top right corner with a
  slowly pulsing `Warn` dot. Text on the picture itself has a dark edge (`HardpointMarkerOverlay.Write`).
  When neither can be had, the ship stands in front of `HoloBackdrop` (hatch, glow, scanline).
- **Target display** (`TargetPane`): bottom center, no panel, shown while anything is targeted; beside the sector map
  while the zoom scope covers its place. The target's name in its team's color, below it its 3D model between two
  arcs, magnification under it. The model is a see-through hologram, all outlines
  (`Hologram`): a ship or a base in that color, an asteroid in its resource's. It is seen down the line of sight from
  our hull with the screen's up: our own yaw and pitch leave it still; it turns with the target, as we move round it, or
  as we roll.
  The left column is about the target, the right one mostly about reaching it:
  - **Ship:** armor blocks on the left arc, shield on the right one (only with a shield part). Left: a status line
    (`Locking 40%`, `Locked`, `In range`, a friend's `Cloaked 60%`), armor, speed. Right: `Nose on` / `Side on` /
    `Tail on` with the angle, shield, range, `Closing` or `Moving away`. `Waiting for ship data` until the class
    def streams; never a baked fallback.
  - **Base:** the same arcs. The status line says whether we can dock, whether it can be captured, or how far a siege
    lock is. Right: size, shield, range to the surface, time to arrive.
  - **Asteroid:** a He3 rock has its ore on the left arc in the rock's color, and what is left of it; any other the
    stations our team can build on it now. Also the miners at work, size, range, time to arrive.
  Hidden under the F3 map.
- **Gauge ring** (`SystemRing`) — around the crosshair. Inner: armor left, shield right. Outer: thrust top left, fuel
  top right, ammo bottom left, energy bottom right. The arcs of each belong to one circle, the outer ones with only
  small gaps between them. All fill from the bottom. A gauge shows only when the hull has the part: no shield, no
  booster and tank, no gun that costs ammo, no cloak or energy gun, no arc. Name in the gauge's color, number pale.
  - **Thrust** is what the engine pushes right now; a small tick marks a held throttle, and backward it reads `Reverse`. A gunner gets none, because
    the captain's isn't sent.
  - **Spares:** `+2` beside ammo or fuel. While one loads, the number becomes `Loading 40%` with a thin sweep inside
    the blocks. A gunner sees the ammo pack load, never the fuel pods.
  - **Inside**, under the crosshair and centered: speed, `Signature nn%` (with fog on), and an eye with `Spotted` while
    an enemy has us on radar. While the zoom scope or the F3 map hides the ring, `Spotted` stands outside at the bottom right.
  - **Outside:** `Autopilot` and `Vector lock` above, `Cloaked nn%` (red once energy runs out) below. Red arcs point at each
    enemy in sight that has just hit us, fading over 1.5 s, far enough out to clear the texts.
  - Its size is a setting ("Gauge ring": Small, Medium, Large); Large is the designed one. It hides while the view is turned
    from the nose. `SystemRing.RingReadout` + `SetMock(readout, scale, hits)` render it standalone in the gallery.
- **Warnings and notes** (`HudAlerts`) — a missile, a lock on us, leaving the sector, being ejected, a lost contact: the
  most urgent nearest the ring. Also plays the missile and out-of-bounds alarms. A gunner gets
  the warnings of the ship they ride. Answers to a key press go through `HudAlerts.Say`.
- **Flight markers** (`TargetMarkers` decides, `MarkerDraw` draws) — every mark over the scene, in flight and on the
  F3 map. Each kind of ship and station has an icon (`MarkerIcons`), our own drawings after the original game's radar
  icons: a shovel for a miner, a cup for a constructor, a star for a station, filled once it is upgraded. A new model
  needs one. The target has its name and range on it (`FocusTag`), with thin shield and armor bars once damaged. An
  enemy hitting us flashes toward white with each hit and shows its type. The arrows toward what is off screen are
  right at the edge, a little see-through, and go over the rest of the flight HUD. Our order stands at the top left
  until it is done: the order, then sector and distance or jumps. How many marks and names show is the player's choice
  (LABELS in GLOSSARY.md); a new mark must follow it.
- **Yes or no** (`AnswerPrompt`) — at the top left, and under the list of bases in the hangar: the vote on our side, then
  a new order, in amber. Each shows its own two keys (by default Y and N, [ and ]). An accepted order stays there in plain text.
  A teammate who is short for a ship comes last and uses the order's keys, so it waits until an order is answered.
- **Quick chat** (`QuickChat`) — a list at the left edge, a digit in front of each line, for who hears it too. It never takes the mouse or the
  flight keys.
- **Slash commands** (`ChatSuggestions`) — typing `/` lists what this pilot may use at the chat field, under it in flight
  and above it in the lobby. Tab takes the marked row, Up and Down mark another, a click takes one too.
- **News of the side** (`HudAlerts.OnAlert`) — one amber or green line under the gauge ring, while the sector pulses on the
  minimap in the same color.
- **Weapons list** (`WeaponsPanel`) — bottom right, one row each: key, name, count, state, and a thin bar while it
  loads or cycles. What stops a gun comes first: `No energy` / `No ammo` (red), `Loading` (amber). An `Ammo` row
  shows when something aboard spends it, and the cargo hold's items follow at the end (`Hold 2 of 4`).
  A gun the pilot switched off says `Off`, a part just mounted `Mounting` with a bar.
- **Inventory** (`InventoryPanel`) — in the place of the weapons list while it is open, drawn with the same rows
  (`HudRow`): every mount and pack by number, then the hold with one item picked. It is worked by keys and the mouse
  keeps flying, so it says its keys at the bottom. A number is green where the picked item would go, bright where the key
  does something else, and dim where it does nothing.
- **Crew gunner HUD** — a gunner has NO HUD of its own beyond the `GunnerStrip`. A turret seat is a
  pilot's seat minus the controls, so it reuses the pilot's flight HUD verbatim: one aim reticle
  (`MarkerDraw.AimReticle`, drawn by `TargetMarkers` on the turret's real firing line — never a
  second "desired aim" mark), the `SystemRing` centred on it reading the RIDDEN hull, the
  `VelocityIndicator` prograde marker, the `WeaponsPanel` cut to one primary row for the seat's gun,
  and the usual nameplates/brackets/Tab cycle. All of them resolve their subject through
  `HudSubject`, which answers "whose hull, whose firing line" once for both seats. The only
  gunner-specific cue is the reticle's `Warn` tint while `TurretController.Clamped` (the mount is
  pinned against its firing arc). Do not add gunner-only chrome without a reason the pilot's
  equivalent cannot carry.
- **TurretBarrelView** — the 3D gun at a MANNED turret station (`Node3D`, not a `Control`): the
  hull's common turret GLB (`turret-model`), sized off the hull's model length and the station's
  `turret-size`, its `team` material tinted with the faction colour (`DesignTokens.Faction`), its house and barrels swung onto the gunner's live aim. An
  unmanned station shows nothing at all.
- **Cloak shimmer** (`CloakFx`) — how a cloaking ship looks, to EVERY viewer that receives it (fog
  decides whether an enemy is streamed at all — this is only the look). The whole external model goes
  translucent (per-instance `Transparency`, capped so the owner's own chase cam still reads the hull —
  `CloakFx.OwnMaxTransparency` 0.75 vs `OtherMaxTransparency` 0.85 for everyone else), and the hull
  meshes get an additive fresnel rim with slow drifting bands, tinted with the ship's **faction**
  colour (`DesignTokens.Faction`) — a
  cloaked hull reads as bent light, not a faded one. Level 0 puts everything back to opaque. The
  hangar's arsenal previews an equipped cloak the same way: `LoadoutPreview.SetCloakPreview(maxLevel,
  tint)` oscillates the shimmer between visible and the part's own `MaxCloaking` while its row is
  selected.
- **During a match** (`MatchFeed`) — at the top right, only when something happens and only for a few seconds: a line for
  each pilot shot down, and the score with the clock when the score changes. Who shot us down is said under the gauge ring,
  and again in the match lobby where we land. The score is never up all the time (the user's choice).
- **Pilots of the match** (`TeamPanel`, F6) — every side's pilots with their figures, and what they fly and where as far as we
  can see it; wide, or small enough to fly beside. Under the wide one, `TeamTools`: whisper, wings, our pay and votes.
  **State of the game** (`GameStatePanel`, `/`): how far each side is from
  winning. **Result** (`Scoreboard`): the finished match over the whole screen, reopened with F6 in the lobby.
- **Command map** (`SectorOverview`, F3) — the sector on a pale grid, ships on stems in their side's color. `MapReadout` at
  the left edge has our ship and our target, as the gauge ring makes way for the map. `OrderBar` at the bottom says who gets
  the next order and what a right-click under the mouse would tell them, or why it can't (`MapWords`, the same refusals as
  the server's), and picks ships that are hard to click. With an AI ship or a teammate picked, a row of verbs lets us say
  what to do there; it goes back to "best fit" after each order.
- **Pilots** (`PilotsView`) — the main menu's second screen (Q and E switch): the ladder with search and sorting, and the
  record of the picked pilot with the last five matches. `PilotsLink` gets it from the public lobby.
- **Find a match** (`MatchBrowser`) — the public list on the left (search, three filters, sortable columns), the picked
  game's star chart, rules and pilots on the right. The arrow keys move the choice, Enter joins, J joins the best one, C
  connects to an address.
- **Match lobby** (`MatchLobby`) — a side on the left and on the right, each with its pilots; between them how the match
  stands and what it waits for, the chart, and the server's rules, which are only shown. More than two sides share the two
  columns, by turns, each with its Join in the first line. The picked pilot's actions show
  under the list. The host steps through the maps with Q and E, or picks one in `MapDialog`. Something the server wants
  everybody to know (an update that is due) is a line of amber text under the chart's heading. While the lobby is up
  (`Lobby.Active`), the sector map and the marks over the view behind it don't draw.
- **Collision-fault alerts** — a standing `AlertBox` (Danger tone) wherever a [Collision Model Fault](GLOSSARY.md)
  must be seen: above the list of games (`ServerLobbyOverlay`, the whole ledger, before a
  join), and top-right on the flight HUD (`Hud`, only what the server fielded in this match) on a `PanelSolid`
  backing — an `AlertBox`'s own 10% wash is unreadable over a sunlit sky. Both poll `CollisionModels.Version`
  and call `Configure` only when it moves. No new component — existing parts only; never clickable.
  `SA_FAULT_COLLISION_MODELS=all` shows both from a dev run.
- **Backgrounds** — `MenuSky` behind the main menu (Find a match, Pilots) and the match lobby: the view turns slowly
  past the stars, and one of the maps' nebulas fades into the next (50 seconds each, 12 of them the change). It is
  darker at the left, top and bottom, where the text is, and with `TextAtRight` at the right too. A new nebula goes
  into its list with a strength that keeps the text readable, checked with `--ui-open=browser` and `lobby`, both with
  `--ui-shot-delay=10`. `MenuBackdrop` (the dark background with a few still stars) is for the other full-screen menus
  without a scene, like Settings. What is shown over the running game lets that shine through instead.
- **Draw helpers** — `UiDraw`: `Row`, `Frame`, `KeyCap`, `TextMiddle`, `Diamond`, `DrawEdgeArrow`.
- **Mouse cursor** — `UiCursor.Apply()` (called once at boot) replaces the OS arrow and I-beam
  with `assets/ui/cursor*.png`: a small angular dark pointer with a pale
  outline, and a matching I-beam. Art is generated by `tools/cursor-gen/gen_cursor.py` — always regenerate there (then
  `godot --headless --import`) instead of editing the PNGs.

## Wiring & gotchas

- **Theme is applied per top-level overlay**, not globally: call `UiTheme.Apply(control)` on each
  full-screen overlay's root (Lobby, Scoreboard, ConnectLinkModal, ServerLobbyOverlay, Chat). A Theme can't
  live on a `CanvasLayer`, and wrapping the Hud in one extra Control would break the
  `GetNode("../../GameNetClient")` relative lookups in Lobby/Chat — don't do that.
- **`FlatButton` draws on top of the stock Button**, so it blanks both the stock styleboxes
  and the stock label (transparent font colors) and paints its own.
- Corners are square: keep `CornerRadius = 0`. Hairline styleboxes set `AntiAliasing = false` so 1px edges stay crisp.
- **Custom-draw nodes read fonts from `UiFonts`** (not the cascaded Theme) so they render
  standalone and survive a cold import cache.
- **Per-frame redraw discipline:** call `QueueRedraw()` only on change in gauges/bars/button-glow.
- **UI scale** (settings, Video) is the root window's `ContentScaleFactor`, capped so the logical
  canvas never drops below **1600×900** — lay screens out to fit that. Auto follows the display's own scale (2 on a
  Retina display). Size and position from
  `GetViewportRect()` / `GetVisibleRect()` (logical), never `GetWindow().Size` (physical pixels), and
  read captured-mouse aim from `ScreenRelative`, not `Relative`. See GLOSSARY "Display Prefs".
- **Fonts need import:** `.import` sidecars are gitignored (same convention as the GLBs); run
  `godot --headless --import` after pulling new fonts. `UiFonts` falls back to the engine font if
  the import cache is cold.

## Game Launcher (Avalonia)

The Game Launcher (`launcher/`, see `launcher/README.md`) is a separate Avalonia app with the look of the game's menus.
It compiles the game's own `DesignTokens.cs`, so a color or size changed there changes both.

- **The window:** the logo and what is going on at the left, with the button that Enter presses; the release notes at the
  right, only when there are some. No panels, no title bar of its own: it can be dragged by its empty top.
- **One thing is said once.** The title names the state; the line under it adds what the title doesn't say; an alert says
  what went wrong and what to do.
- **Background:** a still picture of one of `MenuSky`'s nebulas, taken in the game (`tools/launcher-art`).
- **Controls** (`launcher/App/Controls/`) are ports of the game's with the same names and numbers: `FlatButton`,
  `SectionPanel`, `SoftPanel`, `StatusPill`, `AlertBox`, `ProgressSweepBar` (thinner). Change one, look at the other.
- **`DesignTokens.cs` has to stay simple** for this: `Color.FromHtml`, `new Color(…)`, consts, and nothing else of Godot or
  the game than what `launcher/Core/Theme/*Shim.cs` stand in for. Anything more fails the launcher's build.
- Fonts have to be **static instances** (`tools/font-instancer`: Avalonia ignores variable-font axes, and Saira's default
  `wght` is 100/Thin). Symbols are **vector icons** (`SaIcon`). JetBrains Mono is only for code in release notes.
- A lint in `tests/LauncherTest` rejects colour literals anywhere in `launcher/App`.
- Screenshots without a display: `StellarLauncher --launcher-showcase --launcher-shot=out.png`, or
  `--launcher-fake=<state>` for any window state and for `settings` (`launcher/App/Views/FakeViews.cs`).

## Adding / changing a component

1. Look at the drawn design first, if there is one (issue #180).
2. Add tokens to `DesignTokens`, not inline literals.
3. New types go in `StellarAllegiance.Ui`, no `[GlobalClass]`/`class_name`.
4. Add it to `UiShowcase.cs` and look at it with `godot --path client res://scenes/UiShowcase.tscn
   -- --ui-shot=/tmp/ui.png` (`--ui-open=lobby`, `browser`, `maps`, … opens a screen over the gallery).
5. Work the real screen with `--ui-do="press Join this side; key Enter; type hello; shot /tmp/a.png; quit"` (after
   `--`): it sends real input events, also without a window. The steps are in `UiScript.cs`.
