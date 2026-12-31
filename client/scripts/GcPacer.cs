using System;

// Collects the garbage of a match in small portions. Left alone, the runtime waits for about 8 MB, and in a big fight
// that is one pause of 10 to 20 ms: a visible hitch. A pause is as long as what survives it, so a little and often
// disappears in the frames.
public static class GcPacer
{
    private const long PortionBytes = 1 << 20;

    private static long _last;
    private static int _collections;

    // Once a frame.
    public static void Tick()
    {
        long allocated = GC.GetTotalAllocatedBytes();
        int collections = GC.CollectionCount(0);
        if (collections != _collections) // the runtime got there first
        {
            _collections = collections;
            _last = allocated;
        }
        if (allocated - _last < PortionBytes)
            return;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        _collections = GC.CollectionCount(0);
        _last = allocated;
    }
}
