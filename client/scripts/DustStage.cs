using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;

// The set for `--fx=dust` in FxShowcase: a dusty sector of a stock map, with its clouds, sun, rock belt and a
// few ships, seeded the way the server does it (World.SeedDustClouds / SeedAsteroidBelt) but from a fixed
// seed, so two builds can be compared picture by picture and millisecond by millisecond.
public partial class DustStage : Node3D
{
    // One dusty sector as its map authors it.
    private readonly record struct Look(
        float Radius,
        float Amount,
        float Opacity,
        Color Dust,
        float SunAzimuth,
        float SunElevation,
        Color Sun,
        float SunEnergy,
        float Ambient,
        float GodRays,
        uint NebulaSeed,
        Color NebulaA,
        Color NebulaB
    );

    private static readonly Dictionary<string, Look> Looks = new()
    {
        // brimstone-gambit, Verge: thick rust under a low amber sun
        ["verge"] = new(
            1575f,
            0.85f,
            1f,
            new(0.22f, 0.14f, 0.12f),
            -25f,
            22f,
            new(1f, 0.66f, 0.48f),
            1.4f,
            0.28f,
            0.5f,
            11,
            new(0.5f, 0.22f, 0.2f),
            new(0.26f, 0.14f, 0.32f)
        ),
        // kestrel-cross, Aerie: cold blue-grey, thinner
        ["aerie"] = new(
            1500f,
            0.6f,
            0.7f,
            new(0.2f, 0.22f, 0.28f),
            20f,
            30f,
            new(0.7f, 0.74f, 0.86f),
            2.2f,
            0.32f,
            0f,
            8,
            new(0.24f, 0.26f, 0.4f),
            new(0.16f, 0.2f, 0.34f)
        ),
    };

    private readonly RandomNumberGenerator _rng = new() { Seed = 4242 };
    private Look _look;

    public void Choose(string name) => _look = Looks.GetValueOrDefault(name, Looks["verge"]);

    // The environment row exactly as the wire would deliver it.
    public SectorEnv Env()
    {
        Vector3 sun = SunDir();
        var clouds = new DustCloud[CloudCount()];
        float coverage = _look.Radius * 0.9f;
        for (int i = 0; i < clouds.Length; i++)
        {
            float angle = _rng.RandfRange(0f, Mathf.Tau);
            float r = Mathf.Sqrt(_rng.Randf()) * coverage;
            clouds[i] = new DustCloud
            {
                PosX = Mathf.Cos(angle) * r,
                PosY = _rng.RandfRange(-1f, 1f) * coverage * 0.15f,
                PosZ = Mathf.Sin(angle) * r,
                Radius = CloudRadius() * _rng.RandfRange(0.7f, 1.3f),
                Density = Mathf.Lerp(0.3f, 0.7f, _look.Amount),
            };
        }
        return new SectorEnv
        {
            HasSun = true,
            GodRays = _look.GodRays,
            SunDirX = sun.X,
            SunDirY = sun.Y,
            SunDirZ = sun.Z,
            HasSunColor = true,
            SunColorR = _look.Sun.R,
            SunColorG = _look.Sun.G,
            SunColorB = _look.Sun.B,
            SunEnergy = _look.SunEnergy,
            SunAmbient = _look.Ambient,
            SunSize = -1f,
            HasNebula = true,
            NebulaStyle = StellarAllegiance.Shared.NebulaStyle.DarkCloud,
            HasNebulaSeed = true,
            NebulaSeed = _look.NebulaSeed,
            NebulaIntensity = 0.07f,
            HasNebulaColorA = true,
            NebulaColorAR = _look.NebulaA.R,
            NebulaColorAG = _look.NebulaA.G,
            NebulaColorAB = _look.NebulaA.B,
            HasNebulaColorB = true,
            NebulaColorBR = _look.NebulaB.R,
            NebulaColorBG = _look.NebulaB.G,
            NebulaColorBB = _look.NebulaB.B,
            HasDust = true,
            HasDustColor = true,
            DustColorR = _look.Dust.R,
            DustColorG = _look.Dust.G,
            DustColorB = _look.Dust.B,
            DustOpacity = _look.Opacity,
            DustClouds = clouds,
        };
    }

    private float CloudRadius() => _look.Radius * Mathf.Lerp(0.15f, 0.5f, _look.Amount);

    private int CloudCount()
    {
        float ratio = _look.Radius * 0.9f / CloudRadius();
        return Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(0.6f, 2.8f, _look.Amount) * ratio * ratio), 1, 120);
    }

    private Vector3 SunDir()
    {
        float az = Mathf.DegToRad(_look.SunAzimuth),
            el = Mathf.DegToRad(_look.SunElevation);
        return new Vector3(Mathf.Sin(az) * Mathf.Cos(el), Mathf.Sin(el), Mathf.Cos(az) * Mathf.Cos(el));
    }

    // The rock belt. Returns what the shadow pass wants: each rock and its outline in its own frame.
    public List<(Node3D Node, Vector3[] LocalVerts)> AddRocks()
    {
        var rocks = new List<(Node3D, Vector3[])>();
        var files = Array.FindAll(DirAccess.GetFilesAt("res://assets/asteroids"), f => f.EndsWith(".glb"));
        for (int i = 0; i < 190; i++)
        {
            var (mesh, _, _) = AsteroidRenderer.AsteroidMesh(files[i % files.Length].GetBaseName());
            if (mesh is null)
                continue;
            float angle = _rng.RandfRange(0f, Mathf.Tau);
            float r = _look.Radius * Mathf.Sqrt(_rng.RandfRange(0.12f, 0.9f));
            float size = Mathf.Lerp(6f, 40f, Mathf.Pow(_rng.Randf(), 1.8f));
            float extent = mesh.GetAabb().GetLongestAxisSize() * 0.5f;
            var rock = new MeshInstance3D
            {
                Mesh = mesh,
                Position = new Vector3(
                    Mathf.Cos(angle) * r,
                    _rng.RandfRange(-1f, 1f) * _look.Radius * 0.13f,
                    Mathf.Sin(angle) * r
                ),
                Rotation = new Vector3(_rng.Randf(), _rng.Randf(), _rng.Randf()) * Mathf.Tau,
                Scale = Vector3.One * (size / Mathf.Max(0.001f, extent)),
            };
            AddChild(rock);
            var verts = new List<Vector3>();
            for (int s = 0; s < mesh.GetSurfaceCount(); s++)
                verts.AddRange(mesh.SurfaceGetArrays(s)[(int)Mesh.ArrayType.Vertex].AsVector3Array());
            rocks.Add((rock, ShadowOutline.Extremes(verts)));
        }
        return rocks;
    }

    // Where the camera stands: in the belt looking toward the sun, across it or away from it, or above the
    // sector looking down on the whole field.
    public void Frame(Camera3D cam, string view, float travelled)
    {
        Vector3 sun = SunDir();
        Vector3 flat = new Vector3(sun.X, 0f, sun.Z).Normalized();
        Vector3 side = flat.Cross(Vector3.Up);
        var (from, dir) = view switch
        {
            "side" => (side * (-0.45f * _look.Radius), side),
            "away" => (flat * (0.55f * _look.Radius), -flat),
            "over" => (new Vector3(0f, 1.1f, 0f) * _look.Radius - flat * (1.9f * _look.Radius), Vector3.Zero),
            "rim" => (-side * (1.75f * _look.Radius), side),
            _ => (flat * (-0.5f * _look.Radius), (flat + Vector3.Up * 0.22f).Normalized()),
        };
        if (dir == Vector3.Zero)
            dir = -from.Normalized();
        from += dir * travelled;
        cam.Far = 6000f; // the game camera's
        cam.Fov = 75f;
        cam.LookAtFromPosition(from, from + dir);
    }
}
