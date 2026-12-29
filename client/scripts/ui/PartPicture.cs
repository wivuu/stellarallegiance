using System.Collections.Generic;
using Godot;

namespace StellarAllegiance.Ui;

// A small picture of a part's 3D model, for the hangar's loadout rows. Each model is photographed once and the
// picture is kept: the rows are rebuilt on every click. Reading a picture back holds up the frame, so RenderWarmup
// takes them all behind the menus; one that is still missing is taken when it is first shown.
public partial class PartPicture : TextureRect
{
    public static readonly Vector2I ShownSize = new(88, 60);
    private const int Sharpness = 5; // photographed this much larger, for high-resolution screens

    private static readonly Dictionary<string, Texture2D> Taken = new();

    private readonly string _model;

    // For Godot, which needs a constructor without parameters.
    public PartPicture()
        : this("") { }

    public PartPicture(string resPath)
    {
        _model = resPath;
        CustomMinimumSize = ShownSize;
        ExpandMode = ExpandModeEnum.IgnoreSize;
        StretchMode = StretchModeEnum.KeepAspectCentered;
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
        MouseFilter = MouseFilterEnum.Ignore;
    }

    // Null when the part has no model.
    public static string? PathOf(string? modelName) =>
        string.IsNullOrEmpty(modelName) ? null : $"res://assets/parts/{modelName}.glb";

    public override void _Ready()
    {
        if (Taken.TryGetValue(_model, out var picture))
            Texture = picture;
        else
            Photograph(_model, this);
    }

    public static void TakeAhead(string resPath, Node host)
    {
        if (!Taken.ContainsKey(resPath))
            Photograph(resPath, host);
    }

    // `host` = any node in the tree. If it is a picture itself, it shows the result.
    private static async void Photograph(string model, Node host)
    {
        if (GlbLoader.Load(model) is not { } part)
            return;
        var studio = new SubViewport
        {
            Size = ShownSize * Sharpness,
            OwnWorld3D = true,
            World3D = new World3D(),
            TransparentBg = true,
            Msaa3D = host.GetTree().Root.Msaa3D, // another setting would compile every pipeline again
            RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
        };
        host.AddChild(studio);
        studio.AddChild(part);
        LoadoutPreview.AddLights(studio);
        // The parts are painted dark, for the sun outside; this lamp brings them up to the hull's brightness.
        studio.AddChild(new DirectionalLight3D { LightEnergy = 1.4f, RotationDegrees = new Vector3(-30f, 50f, 0f) });

        // Seen from the front quarter and a little above, its length across the picture.
        GlbLoader.NormalizeLongestAxis(part, 1f);
        Aabb box = GlbLoader.MeshLocalAabb(part);
        Vector3 middle = part.Transform * box.GetCenter();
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
        camera.Size = box.Size.Length() * part.Scale.X; // all of it, whichever way it lies; cropped below

        await host.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        if (!IsInstanceValid(host) || !host.IsInsideTree())
            return; // the row was rebuilt meanwhile; its successor takes the picture
        Image image = studio.GetTexture().GetImage();
        Rect2I filled = image?.GetUsedRect() ?? default;
        if (filled.HasArea())
        {
            image = image!.GetRegion(filled);
            image.GenerateMipmaps();
            Taken[model] = ImageTexture.CreateFromImage(image);
            if (host is PartPicture shown)
                shown.Texture = Taken[model];
        }
        studio.QueueFree();
    }
}
