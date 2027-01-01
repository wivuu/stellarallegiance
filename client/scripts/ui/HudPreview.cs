using System.Collections.Generic;
using System.Linq;
using System.Text;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// A sample of the flight HUD and the chat in it, drawn as the settings say. Beside the settings.
public sealed partial class HudPreview : Control
{
    private static readonly (string Time, ChatLine Line)[] Said =
    [
        ("18:39", new ChatLine(0, 1, "Quill", "good luck all")),
        ("18:40", new ChatLine(1, 0, "Vega", "their bomber is out")),
        ("18:40", new ChatLine(0, 1, "Talon", "where did you all go")),
        ("18:41", new ChatLine(2, 0, "Pike", "Lark, defend the miner in Cinder Spur")),
        ("18:41", new ChatLine(1, 0, "Rook", "on my way")),
        ("18:41", new ChatLine(ChatScope.Whisper, 1, "Talon", "no hard feelings?")),
        ("18:42", new ChatLine(0, 1, "Quill", "nice shot")),
        ("18:42", new ChatLine(0, 0, "★", "Miner 2 unloaded 240 credits")),
        ("18:42", new ChatLine(1, 0, "Vega", "ripcord is up at the outpost")),
    ];

    private readonly Control _marks = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly RichTextLabel _chat = new()
    {
        BbcodeEnabled = true,
        ScrollActive = false,
        FitContent = true,
        MouseFilter = MouseFilterEnum.Ignore,
    };
    private SystemRing? _ring;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
        _marks.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _marks.Draw += DrawMarks;
        AddChild(_marks);
        _chat.AddThemeColorOverride("default_color", DesignTokens.TextHi);
        _chat.AddThemeColorOverride("font_outline_color", new Color(DesignTokens.Void, 0.6f));
        _chat.AddThemeConstantOverride("outline_size", HudDraw.EdgeSize);
        AddChild(_chat);
        Resized += Refresh;
        UserPrefs.Changed += Refresh;
        Refresh();
    }

    public override void _ExitTree() => UserPrefs.Changed -= Refresh;

    private void Refresh()
    {
        _ring?.QueueFree();
        _ring = new SystemRing();
        _ring.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _marks.AddChild(_ring);
        _ring.SetMock(
            new SystemRing.RingReadout(
                Health: 80,
                MaxHealth: 100,
                Shield: 60,
                MaxShield: 100,
                Fuel: 7,
                MaxFuel: 10,
                HasAfterburner: true,
                FuelLoading: false,
                FuelLoadFrac: 0f,
                FuelPods: 0,
                ShowEnergy: false,
                Energy: 0,
                MaxEnergy: 0,
                ShowAmmo: true,
                Ammo: 640,
                MaxAmmo: 960,
                AmmoPacks: 0,
                AmmoLoading: false,
                AmmoLoadFrac: 0f,
                HasCloak: false,
                CloakLevel: 0f,
                CloakEngaged: false,
                Thrust: 0.6f,
                Speed: 61f,
                Signature: 0.9f
            ),
            Mathf.Max(0.6f, UserPrefs.GaugeRingScale * HudLayout.Fit(GetViewportRect().Size)),
            UserPrefs.DamageDirection ? [(0.75f, 1f)] : []
        );
        _marks.Modulate = UiKit.Tint(UserPrefs.HudLight);
        _marks.QueueRedraw();
        ShowChat();
    }

    private void ShowChat()
    {
        int textSize = UserPrefs.ChatTextSize;
        _chat.AddThemeFontSizeOverride("normal_font_size", textSize);
        IEnumerable<(string Time, ChatLine Line)> lines = Said.Where(s =>
            !UserPrefs.ChatTeamOnly || s.Line.FromTeam == 0 || ChatFormat.FromServer(s.Line)
        );
        var text = new StringBuilder();
        foreach (
            var (time, line) in lines.TakeLast(HudLayout.ChatLines(GetViewportRect().Size, UserPrefs.ChatLines, textSize))
        )
            text.Append(ChatFormat.ToBbcode(line, time)).Append('\n');
        _chat.Text = text.ToString();
        _chat.Position = new Vector2(Mathf.Max(200f, Size.X * 0.5f - 200f), HudLayout.ChatTop);
        _chat.Size = new Vector2(Size.X - _chat.Position.X, 0);
    }

    private void DrawMarks()
    {
        var labels = UserPrefs.Labels(map: false);
        bool all = labels == UserPrefs.LabelMode.All;
        Vector2 center = Size * 0.5f;

        // The target: always marked, whatever the labels say.
        Vector2 foe = center + new Vector2(236f, -196f);
        MarkerIcons.Draw(
            _marks,
            MarkerIcons.All().First(i => i.Name.Contains("fighter")).Icon,
            foe,
            9f,
            DesignTokens.Faction1
        );
        Corners(foe, 26f, DesignTokens.Faction1);
        HudDraw.Text(
            _marks,
            foe + new Vector2(0f, 44f),
            "Talon",
            DesignTokens.FactionText1,
            HudDraw.TextSize,
            HorizontalAlignment.Center
        );
        HudDraw.Text(
            _marks,
            foe + new Vector2(0f, 59f),
            "1,204 u",
            DesignTokens.Text2,
            HudDraw.TagSize,
            HorizontalAlignment.Center
        );

        if (labels is UserPrefs.LabelMode.All or UserPrefs.LabelMode.Default)
            Friend(center + new Vector2(-214f, 214f), "Rook");
        if (labels != UserPrefs.LabelMode.None)
        {
            Vector2 gate = center + new Vector2(-244f, -176f);
            MarkerIcons.Draw(_marks, MarkerIcons.Gate, gate, 9f, DesignTokens.TextHi);
            if (labels != UserPrefs.LabelMode.Target)
                Tag(gate, "Aerie Spur", DesignTokens.TextHi);
        }

        if (UserPrefs.ShowConnection)
            HudDraw.Text(
                _marks,
                new Vector2(16f, 18f),
                "FPS 60   Ping 17 ms",
                new Color(DesignTokens.Text2, 0.75f),
                HudDraw.TagSize
            );

        void Friend(Vector2 at, string name)
        {
            MarkerIcons.Draw(
                _marks,
                MarkerIcons.All().First(i => i.Name.Contains("bomber")).Icon,
                at,
                9f,
                DesignTokens.Faction0
            );
            if (all)
                Tag(at, name, DesignTokens.FactionText0);
        }

        void Tag(Vector2 at, string text, Color color) =>
            HudDraw.Text(_marks, at + new Vector2(0f, 26f), text, color, HudDraw.TagSize, HorizontalAlignment.Center);

        void Corners(Vector2 at, float half, Color color)
        {
            foreach (var (x, y) in new[] { (-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f) })
            {
                Vector2 corner = at + new Vector2(x, y) * half;
                _marks.DrawPolyline(
                    [corner - new Vector2(0f, y * 10f), corner, corner - new Vector2(x * 10f, 0f)],
                    color,
                    1.5f,
                    true
                );
            }
        }
    }
}
