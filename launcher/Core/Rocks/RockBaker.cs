using System.Diagnostics;
using StellarAllegiance.Asteroids;
using StellarAllegiance.Launcher.Diagnostics;

namespace StellarAllegiance.Launcher.Rocks;

public readonly record struct RockProgress(int Rock, int Of, int Percent); // the one being made, from 1

// Makes the textures of the asteroids on the player's computer, before the first game after an install or after an
// update that changed them. That is 150 MB the download doesn't have to carry.
public interface IRockBaker
{
    bool Ready { get; }

    // `progress` arrives on any thread. Rocks finished before a cancellation are kept.
    Task MakeAsync(Action<RockProgress> progress, CancellationToken ct);
}

public sealed class RockBaker(RockCache cache, ILauncherLog log) : IRockBaker
{
    private readonly SemaphoreSlim _one = new(1); // a cancelled run may still be finishing its last step

    public bool Ready => cache.Missing().Count == 0;

    public Task MakeAsync(Action<RockProgress> progress, CancellationToken ct) => Task.Run(() => Make(progress, ct), ct);

    private async Task Make(Action<RockProgress> progress, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            log.Info($"making asteroid textures in {cache.Folder}");
            var limits = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1), // one for the window
            };
            var clock = Stopwatch.StartNew();
            cache.Fill((rock, of, done) => progress(new RockProgress(rock, of, (int)(done * 100))), limits);
            log.Info($"made in {clock.Elapsed.TotalSeconds:F1} s");
        }
        finally
        {
            _one.Release();
            // The launcher stays in memory for the whole match: give back what this took (hundreds of MB).
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
