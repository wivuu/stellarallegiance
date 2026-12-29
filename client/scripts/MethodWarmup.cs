using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

// .NET compiles a method the first time it runs. A launch runs hundreds of methods nothing has run before, and
// compiling them was half of its worst frame. This compiles the game's own methods ahead of time, on a thread of
// their own while the menus are up. It runs none of them, static constructors included.
public static class MethodWarmup
{
    private const BindingFlags Everything =
        BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.DeclaredOnly;

    private static volatile bool _stop;

    // Every method is compiled (or it was stopped).
    public static bool Done { get; private set; }

    public static void Start() =>
        new Thread(Run)
        {
            Name = nameof(MethodWarmup),
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        }.Start();

    // The game is quitting.
    public static void Stop() => _stop = true;

    private static void Run()
    {
        var clock = Stopwatch.StartNew();
        int compiled = 0;
        foreach (
            var assembly in new[] { typeof(MethodWarmup).Assembly, typeof(StellarAllegiance.Shared.WeaponDef).Assembly }
        )
        foreach (var type in assembly.GetTypes())
        {
            if (_stop)
                break;
            if (type.ContainsGenericParameters)
                continue; // nothing to compile until it is known what for
            foreach (var method in type.GetMethods(Everything))
                Prepare(method);
            foreach (var constructor in type.GetConstructors(Everything))
                Prepare(constructor);
        }
        Done = true;
        Log.Print($"[MethodWarmup] {compiled} methods in {clock.ElapsedMilliseconds}ms");

        void Prepare(MethodBase method)
        {
            if (
                method.IsAbstract
                || method.ContainsGenericParameters
                || (method.Attributes & MethodAttributes.PinvokeImpl) != 0
                || method.GetMethodImplementationFlags() != MethodImplAttributes.IL
            )
                return;
            try
            {
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                compiled++;
            }
            catch (Exception)
            {
                // It will compile, or fail, when it is first called, as it would have without this.
            }
        }
    }
}
