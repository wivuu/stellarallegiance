using System.Collections.Generic;
using System.Reflection;
using Godot;

// Godot drops a C# class's script when the last object of that class is gone, and has to load it again for the next
// one. That took 0.7 ms for every muzzle flash, and as long for each kind of control when a screen opened. This loads
// all of them once, at startup, and keeps them.
public static class ScriptKeeper
{
    private static readonly List<Script> Kept = [];

    public static void KeepAll()
    {
        foreach (var type in typeof(ScriptKeeper).Assembly.GetTypes())
            if (
                type.GetCustomAttribute<ScriptPathAttribute>(inherit: false) is { } script
                && ResourceLoader.Load<Script>(script.Path) is { } loaded
            )
                Kept.Add(loaded);
    }
}
