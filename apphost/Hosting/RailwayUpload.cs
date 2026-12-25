using System.Diagnostics;
using Microsoft.Extensions.Logging;
using StellarAllegiance.Tools;

namespace StellarAllegiance.AppHost.Hosting;

// The folder `railway up` sends: a temporary copy of the files the target's Dockerfile COPYs, and nothing else.
// Railway refuses an upload somewhere below 326 MB, and the game models alone are bigger than that, so the
// lobby must not carry them and the game server gets them as geometry only (GlbGeometry).
//
// Files come from `git ls-files` (tracked + untracked, minus ignored), so uncommitted edits still deploy while
// build output, .env and other ignored files never leave the machine.
public sealed class RailwayUpload : IDisposable
{
    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("railway-upload-").FullName;

    public static async Task<RailwayUpload> CreateAsync(
        string dockerfile,
        string repoRoot,
        ILogger log,
        CancellationToken ct
    )
    {
        var upload = new RailwayUpload();
        try
        {
            string[] sources = [dockerfile, ".dockerignore", .. CopySources(Path.Combine(repoRoot, dockerfile))];
            long bytes = 0;
            int count = 0;
            foreach (var path in await GitFilesAsync(repoRoot, sources, ct))
            {
                var from = Path.Combine(repoRoot, path);
                if (!File.Exists(from))
                    continue; // tracked, but deleted in the working tree
                var to = Path.Combine(upload.Directory, path);
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
                    await File.WriteAllBytesAsync(to, GlbGeometry.Strip(await File.ReadAllBytesAsync(from, ct), path), ct);
                else
                    File.Copy(from, to);
                bytes += new FileInfo(to).Length;
                count++;
            }
            log.LogInformation("Upload for {Dockerfile}: {Count} files, {Size:0.0} MB", dockerfile, count, bytes / 1e6);
            return upload;
        }
        catch
        {
            upload.Dispose();
            throw;
        }
    }

    public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);

    // Reading the paths from the Dockerfile keeps one list: a new COPY line is uploaded without a second edit.
    static IEnumerable<string> CopySources(string dockerfile) =>
        from line in File.ReadLines(dockerfile)
        let words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        where words.Length >= 3 && words[0] == "COPY" && !words[1].StartsWith("--from=", StringComparison.Ordinal)
        from source in words[1..^1]
        select source;

    static async Task<string[]> GitFilesAsync(string repoRoot, IEnumerable<string> paths, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        foreach (var arg in (string[])["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", .. paths])
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new DistributedApplicationException($"git ls-files failed (exit {process.ExitCode}) in {repoRoot}.");
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
