using StellarAllegiance.Tools;

// glb-geometry <assets dir> <output dir>
//
// Writes a geometry-only copy (GlbGeometry) of every .glb under <assets dir> to the same relative path under
// <output dir>. The two must differ, so a mistyped call can never strip the real art in place.
if (args.Length != 2 || Path.GetFullPath(args[0]) == Path.GetFullPath(args[1]))
{
    Console.Error.WriteLine("usage: glb-geometry <assets dir> <a different output dir>");
    return 2;
}

string[] models = Directory.GetFiles(args[0], "*.glb", SearchOption.AllDirectories);
if (models.Length == 0)
{
    Console.Error.WriteLine($"[glb-geometry] ERROR: no .glb models under {args[0]}");
    return 1;
}

long before = 0,
    after = 0;
foreach (string path in models)
{
    byte[] full = File.ReadAllBytes(path);
    byte[] stripped = GlbGeometry.Strip(full, path);
    string target = Path.Combine(args[1], Path.GetRelativePath(args[0], path));
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllBytes(target, stripped);
    before += full.Length;
    after += stripped.Length;
}
Console.WriteLine($"[glb-geometry] {models.Length} models, {before / 1e6:0.0} MB to {after / 1e6:0.0} MB");
return 0;
