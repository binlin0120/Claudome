using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace ClaudeSetup;

public static class HostRuntime
{
    private sealed record ArchiveEntryExpectation(string RelativePath, long Length, byte[] Sha256);
    private sealed record ArchiveManifest(string FullPath, long Length, long LastWriteUtcTicks, ArchiveEntryExpectation[] Entries);
    private static readonly ConcurrentDictionary<string, ArchiveManifest> ManifestCache = new(StringComparer.OrdinalIgnoreCase);

    private static ArchiveManifest LoadManifest(string archive)
    {
        var fullPath = Path.GetFullPath(archive);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("Archive not found.", fullPath);
        if (ManifestCache.TryGetValue(fullPath, out var cached) &&
            cached.Length == info.Length &&
            cached.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks)
            return cached;

        var list = new List<ArchiveEntryExpectation>();
        using (var zip = ZipFile.OpenRead(fullPath))
        {
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                using var source = entry.Open();
                list.Add(new ArchiveEntryExpectation(
                    entry.FullName.Replace('/', Path.DirectorySeparatorChar),
                    entry.Length,
                    SHA256.HashData(source)));
            }
        }
        var manifest = new ArchiveManifest(fullPath, info.Length, info.LastWriteTimeUtc.Ticks, list.ToArray());
        ManifestCache[fullPath] = manifest;
        return manifest;
    }

    // Do not overwrite DLLs belonging to an already running management worker.
    // Both the management and verification lanes reuse the same verified files.
    public static void ExtractVerified(string archive, string destination)
    {
        HostPlatform.Environment.RestrictPrivateDirectory(destination);
        var manifest = LoadManifest(archive);
        var missing = new ConcurrentBag<string>();
        var mismatch = 0;

        Parallel.ForEach(manifest.Entries, (entry, state) =>
        {
            var path = Paths.Under(destination, entry.RelativePath);
            if (!File.Exists(path))
            {
                missing.Add(entry.RelativePath);
                return;
            }
            try
            {
                var info = new FileInfo(path);
                if (info.Length != entry.Length)
                {
                    Interlocked.Exchange(ref mismatch, 1);
                    state.Stop();
                    return;
                }
                using var current = File.OpenRead(path);
                if (!CryptographicOperations.FixedTimeEquals(entry.Sha256, SHA256.HashData(current)))
                {
                    Interlocked.Exchange(ref mismatch, 1);
                    state.Stop();
                }
            }
            catch
            {
                Interlocked.Exchange(ref mismatch, 1);
                state.Stop();
            }
        });

        if (Volatile.Read(ref mismatch) != 0)
            throw new SetupException("本机管理组件与已核验的归档不一致，请关闭本工具后检查任务私有目录中的管理运行库。");

        if (!missing.IsEmpty)
        {
            var missingSet = new HashSet<string>(missing, StringComparer.OrdinalIgnoreCase);
            using var zip = ZipFile.OpenRead(manifest.FullPath);
            foreach (var entry in zip.Entries)
            {
                var rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                var path = Paths.Under(destination, rel);
                if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
                if (!missingSet.Contains(rel)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!File.Exists(path)) entry.ExtractToFile(path);
            }
        }
    }
}
