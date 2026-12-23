using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace NzbDrone.Core.Plugins;

/// <summary>
/// Skip-unchanged cache for metadata processing. A track file is skipped on
/// later scans when its size/mtime, the Lidarr track identity fields that
/// affect tagging, and the relevant settings are all unchanged since it was
/// last processed. Persisted as JSON under the user config directory so it
/// survives Lidarr restarts (in the linuxserver container that is /config).
/// </summary>
public static class ProcessedFileCache
{
    private static readonly ConcurrentDictionary<string, string> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object IoLock = new();
    private static int _dirty;
    private static bool _loaded;

    private static string CachePath
    {
        get
        {
            var baseDir = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            }
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Path.GetTempPath();
            }
            return Path.Combine(baseDir, "MusicEnhancer", "processed-files.json");
        }
    }

    public static string Fingerprint(string path, string trackIdentity, string optionsKey)
    {
        var info = new FileInfo(path);
        var raw = $"{info.Length}|{info.LastWriteTimeUtc.Ticks}|{trackIdentity}|{optionsKey}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    public static string OptionsKey(MusicEnhancerOptions o)
    {
        // Only settings that change what metadata processing writes.
        // LastFm key value is not included, only whether one is set.
        return string.Join(",", new[]
        {
            o.EnableExplicitTagging, o.EnableOnlineExplicitLookup, o.EnableLibraryTagging,
            o.EnableLyricsLookup, o.EnableBpmLookup, o.EnableComposerLookup,
            o.EnableMoodLookup, o.EnableRecordingMetadataLookup, o.KeepCleanVersions,
            !string.IsNullOrWhiteSpace(o.LastFmApiKey)
        });
    }

    public static bool IsProcessed(string path, string fingerprint)
    {
        EnsureLoaded();
        return Entries.TryGetValue(path, out var existing) && existing == fingerprint;
    }

    public static void MarkProcessed(string path, string fingerprint)
    {
        EnsureLoaded();
        Entries[path] = fingerprint;
        if (Interlocked.Increment(ref _dirty) >= 200)
        {
            Save();
        }
    }

    public static void Flush()
    {
        if (Volatile.Read(ref _dirty) > 0)
        {
            Save();
        }
    }

    private static void EnsureLoaded()
    {
        lock (IoLock)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (File.Exists(CachePath))
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(CachePath));
                    if (loaded != null)
                    {
                        foreach (var pair in loaded) Entries[pair.Key] = pair.Value;
                    }
                }
            }
            catch
            {
                // Corrupt/unreadable cache: start empty, processing still works.
            }
        }
    }

    private static void Save()
    {
        lock (IoLock)
        {
            Interlocked.Exchange(ref _dirty, 0);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                var tmp = CachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<string, string>(Entries)));
                File.Move(tmp, CachePath, true);
            }
            catch
            {
                // Cache persistence is best-effort; in-memory cache still helps.
            }
        }
    }
}
