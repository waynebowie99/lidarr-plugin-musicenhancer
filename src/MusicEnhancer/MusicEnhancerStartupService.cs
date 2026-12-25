using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Notifications;

namespace NzbDrone.Core.Plugins;

/// <summary>
/// Runs a one-off scan of the existing library when Lidarr starts, if the
/// Music Enhancer connection has "Scan library on startup" enabled, and
/// processes an artist after Lidarr rescans it (catching files added outside
/// Lidarr imports, e.g. by Soulsync) if that setting is enabled.
/// </summary>
public class MusicEnhancerStartupService : IHandleAsync<ApplicationStartedEvent>, IHandleAsync<ArtistScannedEvent>
{
    private readonly IArtistService _artistService;
    private readonly IAlbumService _albumService;
    private readonly IContentFilterService _contentFilterService;
    private readonly IMetadataEnhancerService _metadataEnhancerService;
    private readonly INotificationFactory _notificationFactory;
    private readonly Logger _logger;

    public MusicEnhancerStartupService(
        IArtistService artistService,
        IAlbumService albumService,
        IContentFilterService contentFilterService,
        IMetadataEnhancerService metadataEnhancerService,
        INotificationFactory notificationFactory,
        Logger logger)
    {
        _artistService = artistService ?? throw new ArgumentNullException(nameof(artistService));
        _albumService = albumService ?? throw new ArgumentNullException(nameof(albumService));
        _contentFilterService = contentFilterService ?? throw new ArgumentNullException(nameof(contentFilterService));
        _metadataEnhancerService = metadataEnhancerService ?? throw new ArgumentNullException(nameof(metadataEnhancerService));
        _notificationFactory = notificationFactory ?? throw new ArgumentNullException(nameof(notificationFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private MusicEnhancerSettings? SingleEnabledSettings(Func<MusicEnhancerSettings, bool> enabled, string feature)
    {
        var definitions = _notificationFactory.All()
            .Where(d => string.Equals(d.Implementation, nameof(MusicEnhancer), StringComparison.OrdinalIgnoreCase) &&
                        d.Settings is MusicEnhancerSettings settings && enabled(settings))
            .ToList();

        if (definitions.Count == 0)
        {
            _logger.Debug("MusicEnhancer: No connection has {0} enabled", feature);
            return null;
        }

        if (definitions.Count > 1)
        {
            _logger.Warn("MusicEnhancer: Multiple connections have {0} enabled; skipping to avoid conflicting settings. Enable it on only one connection.", feature);
            return null;
        }

        return (MusicEnhancerSettings)definitions[0].Settings;
    }

    public void HandleAsync(ArtistScannedEvent message)
    {
        var settings = SingleEnabledSettings(s => s.ProcessOnArtistRescan, "rescan processing");
        if (settings == null || message.Artist == null) return;

        var options = settings.ToFilterOptions();
        foreach (var album in _albumService.GetAlbumsByArtist(message.Artist.Id)
                     .Where(a => a.Monitored || settings.ScanUnmonitoredAlbumsOnStartup))
        {
            try
            {
                var filteredTrackIds = _contentFilterService.FilterContentForArtist(message.Artist, album, options);
                _metadataEnhancerService.EnhanceMetadataForArtist(message.Artist, album, options, filteredTrackIds);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "MusicEnhancer: Rescan processing failed for album '{0}'", album.Title);
            }
        }

        try
        {
            _contentFilterService.CleanUpRedundantSingles(message.Artist, options);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "MusicEnhancer: Rescan redundant-singles cleanup failed for artist '{0}'", message.Artist.Name);
        }
    }

    public void HandleAsync(ApplicationStartedEvent message)
    {
        var settings = SingleEnabledSettings(s => s.ScanLibraryOnStartup, "startup scanning");
        if (settings == null) return;
        var options = settings.ToFilterOptions();
        var artistsScanned = 0;
        var albumsScanned = 0;
        var incompleteAlbums = 0;
        var incompleteTracks = 0;

        _logger.Info("MusicEnhancer: Starting library scan on startup (action={0})", options.VersionFilterAction);

        try
        {
            // Artists are independent; process several at once. Albums stay
            // sequential within an artist (singles cleanup compares them).
            var monitoredArtists = _artistService.GetAllArtists().Where(a => a.Monitored).ToList();
            Parallel.ForEach(monitoredArtists,
                new ParallelOptions { MaxDegreeOfParallelism = 4 }, artist =>
            {
                var artistNumber = Interlocked.Increment(ref artistsScanned);
                if (artistNumber % 50 == 0)
                    _logger.Info("MusicEnhancer: Startup scan progress: {0}/{1} artists started, {2} albums done, {3} incomplete unmonitored albums so far ({4} missing wanted tracks)",
                        artistNumber, monitoredArtists.Count, albumsScanned, incompleteAlbums, incompleteTracks);

                try
                {
                    foreach (var album in _albumService.GetAlbumsByArtist(artist.Id).Where(a => a.Monitored || settings.ScanUnmonitoredAlbumsOnStartup))
                    {
                        try
                        {
                            var filteredTrackIds = _contentFilterService.FilterContentForArtist(artist, album, options);
                            // Audit before metadata: tagging is the slow part
                            // (online lookups), and audit lines/summary should
                            // not wait behind it. Filtering already ran, so
                            // deletions are reflected in the audit.
                            var missing = _contentFilterService.AuditIncompleteUnmonitoredAlbum(artist, album, options);
                            if (missing > 0) { Interlocked.Increment(ref incompleteAlbums); Interlocked.Add(ref incompleteTracks, missing); }
                            _metadataEnhancerService.EnhanceMetadataForArtist(artist, album, options, filteredTrackIds);
                            Interlocked.Increment(ref albumsScanned);
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "MusicEnhancer: Startup processing failed for album '{0}'", album.Title);
                        }
                    }

                    // Once per artist, after its albums: not per album, so
                    // the comparison set is built a single time.
                    _contentFilterService.CleanUpRedundantSingles(artist, options);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "MusicEnhancer: Startup processing failed for artist '{0}'", artist.Name);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "MusicEnhancer: Startup library scan failed");
            return;
        }

        _logger.Info("MusicEnhancer: Startup library scan complete ({0} artists, {1} albums). Incomplete unmonitored albums: {2} ({3} missing wanted tracks) - dry-run audit only, nothing re-monitored or searched", artistsScanned, albumsScanned, incompleteAlbums, incompleteTracks);
    }
}
