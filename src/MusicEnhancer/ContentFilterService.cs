using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;

namespace NzbDrone.Core.Plugins;

/// <summary>
/// Service for filtering content based on version types.
/// Identifies remixes, edits, live versions, acoustic versions, etc.
/// Unmonitors albums and deletes unwanted track files.
/// </summary>
public interface IContentFilterService
{
    HashSet<int> FilterContentForArtist(Artist artist, Album importedAlbum, MusicEnhancerOptions options);

    /// <summary>
    /// Artist-level pass: unmonitor monitored singles whose every track is
    /// already on a monitored album/EP by the same artist. Returns how many
    /// singles were acted on (or would be, in FlagOnly mode).
    /// </summary>
    int CleanUpRedundantSingles(Artist artist, MusicEnhancerOptions options);

    /// Dry-run audit: log unmonitored Album/EP/compilation with files but
    /// missing wanted tracks. Returns missing wanted count (0 = complete
    /// or not applicable). Changes nothing.
    int AuditIncompleteUnmonitoredAlbum(Artist artist, Album album, MusicEnhancerOptions options);
}

public class ContentFilterService : IContentFilterService
{
    // Duration tolerance for a single track to count as the same recording
    // as an album/EP track (matches the old Unique Singles default).
    private const int SingleDurationToleranceMs = 3000;

    // One singles pass per artist at a time; import, startup and rescan
    // processing can overlap and must not double-act on the same single.
    private static readonly ConcurrentDictionary<int, byte> SinglesPassInProgress = new();

    private readonly Logger _logger;
    private readonly ITrackService _trackService;
    private readonly IMediaFileService _mediaFileService;
    private readonly IDeleteMediaFiles _deleteMediaFiles;
    private readonly IAlbumService _albumService;

    public ContentFilterService(Logger logger, ITrackService trackService, IMediaFileService mediaFileService, IDeleteMediaFiles deleteMediaFiles, IAlbumService albumService)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _trackService = trackService ?? throw new ArgumentNullException(nameof(trackService));
        _mediaFileService = mediaFileService ?? throw new ArgumentNullException(nameof(mediaFileService));
        _deleteMediaFiles = deleteMediaFiles ?? throw new ArgumentNullException(nameof(deleteMediaFiles));
        _albumService = albumService ?? throw new ArgumentNullException(nameof(albumService));
    }

    public HashSet<int> FilterContentForArtist(Artist artist, Album importedAlbum, MusicEnhancerOptions options)
    {
        var excludedTrackIds = new HashSet<int>();
        if (artist == null)
        {
            throw new ArgumentNullException(nameof(artist));
        }

        if (importedAlbum == null)
        {
            throw new ArgumentNullException(nameof(importedAlbum));
        }

        if (options == null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        var albumType = string.IsNullOrWhiteSpace(importedAlbum.AlbumType) ? "Album" : importedAlbum.AlbumType;

        var isCompilation = importedAlbum.SecondaryTypes?.Any(t => string.Equals(t.Name, "Compilation", StringComparison.OrdinalIgnoreCase)) == true;
        if (!options.ReleaseTypesToFilter.Contains(albumType) && !(isCompilation && options.ReleaseTypesToFilter.Contains("Compilation")))
        {
            _logger.Debug("MusicEnhancer: Skipping album '{AlbumTitle}' because release type '{AlbumType}' is not enabled for filtering", importedAlbum.Title, albumType);
            return excludedTrackIds;
        }

        if (options.VersionFilterAction == VersionFilterAction.Skip)
        {
            _logger.Info("MusicEnhancer: Version filter action is 'Skip'; not checking album '{AlbumTitle}'", importedAlbum.Title);
            return excludedTrackIds;
        }

        _logger.Debug("MusicEnhancer: Filtering content for artist '{ArtistName}', album '{AlbumTitle}'", artist.Name, importedAlbum.Title);

        try
        {
            // Only process albums that have been downloaded (have track files)
            var tracks = _trackService.GetTracksByAlbum(importedAlbum.Id) ?? new List<Track>();
            var tracksWithFiles = tracks.Where(t => t.TrackFileId > 0).ToList();

            if (tracksWithFiles.Count == 0)
            {
                _logger.Debug("MusicEnhancer: Album '{AlbumTitle}' has no downloaded tracks. Skipping.", importedAlbum.Title);
                return excludedTrackIds;
            }

            var versionTracks = new List<(Track Track, VersionType Type)>();

            // Soundtrack cues are legitimately short / titled interlude etc.
            var isSoundtrack = importedAlbum.SecondaryTypes?.Any(t => string.Equals(t.Name, "Soundtrack", StringComparison.OrdinalIgnoreCase)) == true ||
                (importedAlbum.Title?.Contains("soundtrack", StringComparison.OrdinalIgnoreCase) ?? false);
            foreach (var track in tracksWithFiles)
            {
                var versionInfo = VersionMatcher.MatchVersion(track);
                if (isSoundtrack && versionInfo?.VersionType == VersionType.NonMusic) continue;

                // Commentary is often a very short spoken interlude, so it
                // ignores both duration gates. Remixes and instrumentals are
                // routinely longer than the original, so they ignore the
                // maximum gate; the minimum still guards short interludes.
                var type = versionInfo?.VersionType;
                var tooShort = track.Duration < options.MinimumTrackDurationMs;
                var tooLong = track.Duration > options.MaximumTrackDurationMs;
                if (type != VersionType.Commentary && type != VersionType.NonMusic &&
                    (tooShort || (tooLong && type != VersionType.Remix && type != VersionType.Instrumental)))
                {
                    continue;
                }

                if (versionInfo != null)
                {
                    if (ShouldFilterVersion(versionInfo.VersionType, options))
                    {
                        if (!HasCompatibleFile(track, versionInfo.VersionType)) continue;
                        if (options.KeepCleanVersions && versionInfo.VersionType != VersionType.Commentary && versionInfo.VersionType != VersionType.NonMusic && HasCleanAdvisory(track) != false)
                        {
                            _logger.Debug("MusicEnhancer: Preserving track '{0}' with a clean or unverified advisory", track.Title);
                            continue;
                        }
                        if (options.VersionFilterAction == VersionFilterAction.Unmonitor && !HasVerifiedVersion(artist, track, versionInfo.VersionType))
                        {
                            _logger.Debug("MusicEnhancer: File for '{0}' has no matching version marker or recording ID; leaving it unchanged", track.Title);
                            continue;
                        }
                        versionTracks.Add((track, versionInfo.VersionType));
                        excludedTrackIds.Add(track.Id);
                        _logger.Debug("MusicEnhancer: Track '{TrackTitle}' detected as {VersionType} - {Reason}", track.Title, versionInfo.VersionType, versionInfo.Reason);
                    }
                }
            }

            if (versionTracks.Count == 0)
            {
                _logger.Debug("MusicEnhancer: No unwanted tracks found in album '{AlbumTitle}'", importedAlbum.Title);
                return excludedTrackIds;
            }

            if (options.VersionFilterAction != VersionFilterAction.Unmonitor)
            {
                _logger.Info(
                    "MusicEnhancer: Detected {Count} version track(s) in album '{AlbumTitle}'. Action is not 'Unmonitor', so no files will be deleted or unmonitored.",
                    versionTracks.Count,
                    importedAlbum.Title);
                return excludedTrackIds;
            }

            HandleCleanup(artist, importedAlbum, tracks, versionTracks, options);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "MusicEnhancer: Error filtering content");
        }
        return excludedTrackIds;
    }

    public int AuditIncompleteUnmonitoredAlbum(Artist artist, Album album, MusicEnhancerOptions options)
    {
        if (album.Monitored || IsReleaseType(album, "Single")) return 0;
        var tracks = _trackService.GetTracksByAlbum(album.Id) ?? new List<Track>();
        if (tracks.Count == 0 || tracks.All(t => t.TrackFileId <= 0)) return 0;
        var isSoundtrack = album.SecondaryTypes?.Any(t => string.Equals(t.Name, "Soundtrack", StringComparison.OrdinalIgnoreCase)) == true ||
            (album.Title?.Contains("soundtrack", StringComparison.OrdinalIgnoreCase) ?? false);
        bool Wanted(Track track)
        {
            var v = VersionMatcher.MatchVersion(track);
            if (v == null || !ShouldFilterVersion(v.VersionType, options)) return true;
            if (isSoundtrack && v.VersionType == VersionType.NonMusic) return true;
            var tooShort = track.Duration < options.MinimumTrackDurationMs;
            var tooLong = track.Duration > options.MaximumTrackDurationMs;
            if (v.VersionType != VersionType.Commentary && v.VersionType != VersionType.NonMusic &&
                (tooShort || (tooLong && v.VersionType != VersionType.Remix && v.VersionType != VersionType.Instrumental))) return true;
            return false;
        }
        var wanted = tracks.Where(Wanted).ToList();
        var missing = wanted.Where(t => t.TrackFileId <= 0).ToList();
        if (missing.Count == 0) return 0;
        _logger.Info("MusicEnhancer: Incomplete unmonitored album '{0}' by '{1}': {2}/{3} wanted tracks present, missing: {4}",
            album.Title, artist.Name, wanted.Count - missing.Count, wanted.Count,
            string.Join(", ", missing.Take(10).Select(t => t.Title)) + (missing.Count > 10 ? $" (+{missing.Count - 10} more)" : ""));
        return missing.Count;
    }

    public int CleanUpRedundantSingles(Artist artist, MusicEnhancerOptions options)
    {
        ArgumentNullException.ThrowIfNull(artist);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.CleanUpRedundantSingles || options.VersionFilterAction == VersionFilterAction.Skip) return 0;
        if (!SinglesPassInProgress.TryAdd(artist.Id, 0))
        {
            _logger.Debug("MusicEnhancer: Redundant-singles pass already running for '{0}'; skipping", artist.Name);
            return 0;
        }

        try
        {
            var albums = _albumService.GetAlbumsByArtist(artist.Id) ?? new List<Album>();
            var singles = albums.Where(a => a.Monitored && IsReleaseType(a, "Single")).ToList();
            if (singles.Count == 0) return 0;

            // Comparison set: tracks on monitored albums/EPs only. A match on
            // an unmonitored release does not make the single redundant, since
            // that release may be unwanted or incomplete.
            var comparison = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            foreach (var album in albums.Where(a => a.Monitored && (IsReleaseType(a, "Album") || IsReleaseType(a, "EP"))))
            {
                foreach (var track in _trackService.GetTracksByAlbum(album.Id) ?? new List<Track>())
                {
                    var key = NormalizeTitle(track.Title);
                    if (key.Length == 0) continue;
                    if (!comparison.TryGetValue(key, out var durations))
                        comparison[key] = durations = new List<int>();
                    durations.Add(track.Duration);
                }
            }
            if (comparison.Count == 0) return 0;

            var acted = 0;
            foreach (var single in singles)
            {
                try
                {
                    var tracks = _trackService.GetTracksByAlbum(single.Id) ?? new List<Track>();
                    var downloaded = tracks.Where(t => t.TrackFileId > 0).ToList();
                    if (tracks.Count == 0 || downloaded.Count == 0)
                    {
                        _logger.Debug("MusicEnhancer: Keeping single '{0}' by '{1}': no downloaded track files", single.Title, artist.Name);
                        continue;
                    }

                    // Every track must be redundant, downloaded or not: one
                    // exclusive track keeps the whole single.
                    var exclusive = tracks.FirstOrDefault(t => !IsRedundant(t, comparison));
                    if (exclusive != null)
                    {
                        _logger.Debug("MusicEnhancer: Keeping single '{0}' by '{1}': track '{2}' is not on a monitored album/EP", single.Title, artist.Name, exclusive.Title);
                        continue;
                    }

                    acted++;
                    if (options.VersionFilterAction != VersionFilterAction.Unmonitor)
                    {
                        _logger.Info("MusicEnhancer: Single '{0}' by '{1}' is fully redundant with monitored albums/EPs. Action is not 'Unmonitor', so it stays monitored.", single.Title, artist.Name);
                        continue;
                    }

                    _logger.Info("MusicEnhancer: Unmonitoring redundant single '{0}' by '{1}' (all {2} track(s) on monitored albums/EPs)", single.Title, artist.Name, tracks.Count);
                    _albumService.SetAlbumMonitored(single.Id, false);
                    if (options.DeleteFilesAfterUnmonitor)
                    {
                        foreach (var track in downloaded)
                        {
                            DeleteTrackFile(artist, track, null);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "MusicEnhancer: Redundant-singles cleanup failed for single '{0}'", single.Title);
                }
            }
            return acted;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "MusicEnhancer: Redundant-singles cleanup failed for artist '{0}'", artist.Name);
            return 0;
        }
        finally
        {
            SinglesPassInProgress.TryRemove(artist.Id, out _);
        }
    }

    private static bool IsReleaseType(Album album, string type) =>
        string.Equals(album.AlbumType?.Trim(), type, StringComparison.OrdinalIgnoreCase);

    private static bool IsRedundant(Track track, Dictionary<string, List<int>> comparison)
    {
        var key = NormalizeTitle(track.Title);
        if (key.Length == 0 || !comparison.TryGetValue(key, out var durations)) return false;
        // Duration must agree within tolerance when both sides know it; an
        // unknown duration (0) on either side falls back to the title match.
        return durations.Any(d => track.Duration <= 0 || d <= 0 ||
            Math.Abs(track.Duration - d) <= SingleDurationToleranceMs);
    }

    internal static string NormalizeTitle(string? title) => VersionMatcher.NormalizeTitle(title);

    private bool ShouldFilterVersion(VersionType versionType, MusicEnhancerOptions options)
    {
        return versionType switch
        {
            VersionType.Remix => options.EnableRemixFiltering,
            VersionType.Edit => options.EnableEditVersionFiltering,
            VersionType.Version => options.EnableVersionFiltering,
            VersionType.Live => options.EnableLiveVersionFiltering,
            VersionType.Acoustic => options.EnableAcousticVersionFiltering,
            VersionType.Demo => options.EnableDemoVersionFiltering,
            VersionType.Clean => !options.KeepCleanVersions,
            VersionType.Commentary => options.EnableCommentaryFiltering,
            VersionType.Instrumental => options.EnableInstrumentalFiltering,
            VersionType.NonMusic => options.EnableNonMusicFiltering,
            _ => false
        };
    }

    private bool HasCompatibleFile(Track track, VersionType type)
    {
        if (!Guid.TryParse(track.ForeignRecordingId, out _)) return true;
        try
        {
            var file = _mediaFileService.Get(track.TrackFileId);
            if (file != null && file.Id == track.TrackFileId && !string.IsNullOrWhiteSpace(file.Path) && System.IO.File.Exists(file.Path))
            {
                if (MusicFileIdentity.HasNoRecordingIdConflict(file.Path, track)) return true;
                // Embedded IDs frequently point at the original recording even
                // when the file is the remix/instrumental. For those two types
                // the file's own title marker is direct evidence, so it
                // overrides the ID conflict for filtering/deletion. Metadata
                // writes use their own title-match correction (see
                // MusicFileIdentity.ClassifyRecordingId).
                if (HasTitleMarkerEvidence(file.Path, track, type))
                {
                    _logger.Debug("MusicEnhancer: Title marker overrides recording ID conflict for '{0}'", track.Title);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "MusicEnhancer: Unable to verify the recording for '{0}'", track.Title);
        }
        _logger.Debug("MusicEnhancer: File for '{0}' is missing or has a conflicting recording ID; skipping filter action", track.Title);
        return false;
    }

    /// <summary>
    /// True when the file's embedded title carries the same remix/instrumental
    /// marker as the Lidarr track and both titles name the same base song.
    /// </summary>
    private bool HasTitleMarkerEvidence(string path, Track track, VersionType type)
    {
        if (type != VersionType.Remix && type != VersionType.Instrumental && type != VersionType.NonMusic) return false;
        try
        {
            using var audio = TagLib.File.Create(path);
            var embedded = audio.Tag.Title;
            if (string.IsNullOrWhiteSpace(embedded)) return false;
            if (VersionMatcher.MatchVersion(new Track { Title = embedded, Duration = track.Duration })?.VersionType != type) return false;
            var embeddedBase = VersionMatcher.BaseTitle(embedded);
            return string.Equals(embeddedBase, VersionMatcher.BaseTitle(track.Title), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "MusicEnhancer: Unable to read embedded title for '{0}'", track.Title);
            return false;
        }
    }

    private bool? HasCleanAdvisory(Track track)
    {
        try
        {
            var file = _mediaFileService.Get(track.TrackFileId);
            if (file == null || file.Id != track.TrackFileId || string.IsNullOrWhiteSpace(file.Path) || !System.IO.File.Exists(file.Path)) return null;
            return AdvisoryTagWriter.IsKnownClean(file.Path);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "MusicEnhancer: Unable to inspect advisory for '{0}'", track.Title);
            return null;
        }
    }

    private bool HasVerifiedVersion(Artist artist, Track track, VersionType type)
    {
        try
        {
            var file = _mediaFileService.Get(track.TrackFileId);
            if (file == null || file.Id != track.TrackFileId || string.IsNullOrWhiteSpace(file.Path) || !System.IO.File.Exists(file.Path) || !MusicFileIdentity.IsWithinArtistFolder(artist, file.Path)) return false;
            using var audio = TagLib.File.Create(file.Path);
            if (Guid.TryParse(track.ForeignRecordingId, out var expected) &&
                Guid.TryParse(audio.Tag.MusicBrainzTrackId, out var existing) && expected == existing) return true;
            if (!string.IsNullOrWhiteSpace(audio.Tag.Title) &&
                string.Equals(audio.Tag.Title.Trim(), track.Title?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                VersionMatcher.MatchVersion(new Track { Title = audio.Tag.Title, Duration = track.Duration })?.VersionType == type) return true;
            return HasTitleMarkerEvidence(file.Path, track, type);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "MusicEnhancer: Unable to verify version metadata for '{0}'", track.Title);
            return false;
        }
    }

    private void HandleCleanup(Artist artist, Album album, List<Track> allTracks, List<(Track Track, VersionType Type)> versionTracks, MusicEnhancerOptions options)
    {
        // Never unmonitor an album containing unmatched or undownloaded tracks.
        if (allTracks.Count > 0 && versionTracks.Count == allTracks.Count)
        {
            _logger.Info("MusicEnhancer: Unmonitoring album '{0}' because all its tracks matched", album.Title);
            _albumService.SetAlbumMonitored(album.Id, false);
        }
        else
        {
            _logger.Debug("MusicEnhancer: Album '{0}' contains unmatched or undownloaded tracks; leaving it monitored. Lidarr does not support individual track monitoring.", album.Title);
        }

        if (!options.DeleteFilesAfterUnmonitor) return;

        foreach (var (track, type) in versionTracks)
        {
            DeleteTrackFile(artist, track, type);
        }
    }

    // type is null for redundant-single deletion, where there is no version
    // marker to verify; the shared/exists/inside-artist-folder safeguards
    // still apply, but not the recording-ID conflict check.
    private void DeleteTrackFile(Artist artist, Track track, VersionType? type)
    {
        try
        {
            var linkedTracks = _trackService.GetTracksByFileId(track.TrackFileId);
            if (linkedTracks.Count != 1 || linkedTracks[0].Id != track.Id)
            {
                _logger.Debug("MusicEnhancer: Skipping shared or ambiguous file for track '{0}'", track.Title);
                return;
            }

            var trackFile = _mediaFileService.Get(track.TrackFileId);
            if (trackFile == null || trackFile.Id != track.TrackFileId || string.IsNullOrWhiteSpace(trackFile.Path))
            {
                _logger.Debug("MusicEnhancer: No track file found for '{0}'", track.Title);
                return;
            }

            if (!System.IO.File.Exists(trackFile.Path) ||
                (type != null && !MusicFileIdentity.HasNoRecordingIdConflict(trackFile.Path, track) && !HasTitleMarkerEvidence(trackFile.Path, track, type.Value)))
            {
                _logger.Debug("MusicEnhancer: Matched file for '{0}' is missing or has a conflicting recording ID; skipping deletion", track.Title);
                return;
            }

            if (!MusicFileIdentity.IsWithinArtistFolder(artist, trackFile.Path))
            {
                _logger.Debug("MusicEnhancer: Matched file for '{0}' is outside its artist folder; skipping deletion", track.Title);
                return;
            }

            // Use Lidarr's artist-aware deletion/recycle-bin path, not a user-facing reason as a folder name.
            _deleteMediaFiles.DeleteTrackFile(artist, trackFile);
            _logger.Info("MusicEnhancer: Deleted matched track file '{0}'", trackFile.Path);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "MusicEnhancer: Failed to delete matched file for track '{0}'", track.Title);
        }
    }
}
