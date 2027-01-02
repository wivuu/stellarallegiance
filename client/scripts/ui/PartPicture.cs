using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// A small picture of a part, a ship or a base, for the rows of the hangar and of the investments. Parts have a painting
// (assets/part-pictures/, named like the model). What has none is photographed: each 3D model once, and the picture is
// kept, because the rows are rebuilt on every click. Reading a picture back holds up the
// frame, so RenderWarmup takes them all behind the menus; one that is still missing (a painted hull: the paints are only
// known in a match) is taken when it is first shown, one after the other.
public partial class PartPicture : TextureRect
{
    public static readonly Vector2I ShownSize = new(88, 60);
    private const int Sharpness = 5; // photographed this much larger, for high-resolution screens

    private static readonly Dictionary<string, Texture2D> Taken = new(); // by model and paint
    private static readonly HashSet<string> Ordered = [];
    private static bool _busy; // one is being taken

    private readonly string _model;
    private readonly string _paint;

    // For Godot, which needs a constructor without parameters.
    public PartPicture()
        : this("") { }

    // `paint` = the hull's or the base's own paint, on a model that others have too.
    public PartPicture(string resPath, string paint = "")
    {
        (_model, _paint) = (resPath, paint);
        CustomMinimumSize = ShownSize;
        ExpandMode = ExpandModeEnum.IgnoreSize;
        StretchMode = StretchModeEnum.KeepAspectCentered;
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
        MouseFilter = MouseFilterEnum.Ignore;
    }

    // Null when the part has no model.
    public static string? PathOf(string? modelName) => In("parts", modelName);

    public static string? OfShip(string? modelName) => In("ships", modelName);

    public static string? OfBase(string? modelName) => In("bases", modelName);

    // What launches or drops something has the model of that.
    public static string? OfWeapon(WeaponDef? w) =>
        In(
            w?.Kind switch
            {
                WeaponKind.Missile => "missiles",
                WeaponKind.Mine => "mines",
                WeaponKind.Chaff => "chaff",
                WeaponKind.Probe => "probes",
                _ => "parts",
            },
            w?.ModelName
        );

    // Supplies have the model of what is dropped, or their own if nothing is (fuel, ammunition).
    public static string? OfCargo(DefRegistry defs, uint cargoId) =>
        defs.DispenserForCargo(cargoId) is { ModelName.Length: > 0 } dispenser
            ? OfWeapon(dispenser)
            : In("parts", defs.GetCargoItem(cargoId)?.ModelName);

    // A loose item (ItemKind).
    public static string? OfItem(DefRegistry defs, byte kind, uint itemId) =>
        kind switch
        {
            ItemKind.Cargo => OfCargo(defs, itemId),
            ItemKind.Equipment => PathOf(defs.GetEquipment((ushort)itemId)?.ModelName),
            _ => OfWeapon(defs.GetWeapon(itemId)),
        };

    // Is this one of the models there are pictures of?
    public static bool Shows(string path) => Folders.Any(f => path.Contains($"/{f}/"));

    private static readonly string[] Folders = ["parts", "missiles", "mines", "chaff", "probes", "ships", "bases"];

    private static string? In(string folder, string? model) =>
        string.IsNullOrEmpty(model) ? null : $"res://assets/{folder}/{model}.glb";

    public override void _Ready()
    {
        Photograph(GetTree(), _model, _paint);
        _Process(0);
    }

    public override void _Process(double delta)
    {
        if (!Taken.TryGetValue(_model + _paint, out var picture))
            return;
        Texture = picture;
        SetProcess(false);
    }

    // Ships and bases are never painted: they show the paint of the match.
    private static Texture2D? Painting(string model)
    {
        string path = $"res://assets/part-pictures/{model.GetFile().GetBaseName()}.png";
        return model.Contains("/ships/") || model.Contains("/bases/") || !ResourceLoader.Exists(path)
            ? null
            : ResourceLoader.Load<Texture2D>(path);
    }

    public static void TakeAhead(string resPath, SceneTree tree) => Photograph(tree, resPath, "");

    // On its own, because the row that asked for it may be gone before it is done.
    private static async void Photograph(SceneTree tree, string model, string paint)
    {
        if (model.Length == 0 || !Ordered.Add(model + paint))
            return;
        if (Painting(model) is { } painting)
        {
            Taken[model + paint] = painting;
            return;
        }
        bool isBase = model.Contains("/bases/");
        string name = model.GetFile().GetBaseName();
        if (isBase)
            StationTextures.Pose(name, true);
        do await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        while (_busy || (isBase && !StationTextures.Ready(name)));
        if (GlbLoader.Load(model) is { } part)
        {
            _busy = true;
            if (paint.Length > 0)
                ModelPaint.Apply(part, isBase ? ModelPaint.Bases : ModelPaint.Ships, paint);
            if (isBase)
                part.RotateX(CollisionConfig.BaseModelPitchRadians); // upright, as in the world
            var studio = Studio(tree, part);
            await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            Image image = studio.GetTexture().GetImage();
            Rect2I filled = image?.GetUsedRect() ?? default;
            if (filled.HasArea())
            {
                image = image!.GetRegion(filled);
                image.GenerateMipmaps();
                Taken[model + paint] = ImageTexture.CreateFromImage(image);
            }
            studio.QueueFree();
            _busy = false;
        }
        if (isBase)
            StationTextures.Pose(name, false);
    }

    private static SubViewport Studio(SceneTree tree, Node3D model)
    {
        var studio = new SubViewport
        {
            Size = ShownSize * Sharpness,
            OwnWorld3D = true,
            World3D = new World3D(),
            TransparentBg = true,
            Msaa3D = tree.Root.Msaa3D, // another setting would compile every pipeline again
            RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
        };
        tree.Root.AddChild(studio);
        studio.AddChild(model);
        LoadoutPreview.AddLights(studio);
        // The parts are painted dark, for the sun outside; this lamp brings them up to the hull's brightness.
        studio.AddChild(new DirectionalLight3D { LightEnergy = 1.4f, RotationDegrees = new Vector3(-30f, 50f, 0f) });

        // Seen from the front quarter and a little above, its length across the picture.
        GlbLoader.NormalizeLongestAxis(model, 1f);
        Aabb box = model.Transform * GlbLoader.MeshLocalAabb(model);
        Vector3 middle = box.GetCenter();
        var camera = new Camera3D
        {
            Projection = Camera3D.ProjectionType.Orthogonal,
            Near = 0.05f,
            Far = 10f,
            Environment = LoadoutPreview.Ambient(),
        };
        studio.AddChild(camera);
        bool lengthIsZ = box.Size.Z >= box.Size.X;
        camera.LookAtFromPosition(
            middle + (lengthIsZ ? new Vector3(1f, 0.55f, 0.6f) : new Vector3(0.6f, 0.55f, 1f)).Normalized() * 4f,
            middle
        );
        camera.Size = box.Size.Length(); // all of it, whichever way it lies; cropped below
        return studio;
    }
}
