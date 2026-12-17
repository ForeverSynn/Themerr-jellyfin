using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Themerr.Configuration;
using Jellyfin.Plugin.Themerr.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.Themerr
{
    /// <summary>
    /// Manages theme song downloads and library synchronisation for the Themerr plugin.
    /// </summary>
    public class ThemerrManager : IDisposable
    {
        private static readonly TimeSpan ThemerrDbCacheDuration = TimeSpan.FromHours(24);
        private static readonly Lock InitialUpdateLock = new Lock();

        private static readonly Dictionary<string, Task> InitialUpdateTasks =
            new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> InitialUpdateRequiredDatabasePaths =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> InitialUpdateCompletedDatabasePaths =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly HttpClient DefaultHttpClient = new HttpClient();

        private readonly ILibraryManager _libraryManager;
        private readonly Timer _timer;
        private readonly ILogger<ThemerrManager> _logger;
        private readonly IYoutubeClientWrapper _youtubeClientWrapper;
        private readonly ThemerrRepository _themerrRepository;
        private readonly HttpClient _httpClient;
        private readonly Func<BaseItem, IReadOnlyList<BaseItem>> _themeSongProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="ThemerrManager"/> class.
        /// </summary>
        /// <param name="applicationPaths">The application paths.</param>
        /// <param name="libraryManager">The library manager.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="youtubeClientWrapper">The YouTube client wrapper. Uses the default implementation when null.</param>
        /// <param name="themerrRepository">The Themerr sqlite repository. Uses the default implementation when null.</param>
        /// <param name="httpClient">The HTTP client used to query ThemerrDB. Uses the default client when null.</param>
        /// <param name="themeSongProvider">The provider used to read existing theme songs. Uses Jellyfin items when null.</param>
        public ThemerrManager(
            IApplicationPaths applicationPaths,
            ILibraryManager libraryManager,
            ILogger<ThemerrManager> logger,
            IYoutubeClientWrapper youtubeClientWrapper = null,
            ThemerrRepository themerrRepository = null,
            HttpClient httpClient = null,
            Func<BaseItem, IReadOnlyList<BaseItem>> themeSongProvider = null)
        {
            _libraryManager = libraryManager;
            _logger = logger;
            _timer = new Timer(_ => OnTimerElapsed(), null, Timeout.Infinite, Timeout.Infinite);
            _youtubeClientWrapper = youtubeClientWrapper ?? new YoutubeClientWrapper();
            _themerrRepository = themerrRepository ??
                new ThemerrRepository(ThemerrDatabasePath.GetDatabasePath(applicationPaths), logger);
            _httpClient = httpClient ?? DefaultHttpClient;
            _themeSongProvider = themeSongProvider ?? (item => item.GetThemeSongs());
        }

        /// <summary>
        /// Get TMDB id from an item.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>TMDB id.</returns>
        public static string GetTmdbId(BaseItem item)
        {
            var tmdbId = item.GetProviderId(MetadataProvider.Tmdb);
            return tmdbId;
        }

        /// <summary>
        /// Get the path to the theme song.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>The path to the theme song.</returns>
        public static string GetThemePath(BaseItem item)
        {
            return ThemerrMediaPath.GetThemePath(item);
        }

        /// <summary>
        /// Get the path to the themerr data file.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>The path to the themerr data file.</returns>
        public static string GetThemerrDataPath(BaseItem item)
        {
            return ThemerrMediaPath.GetThemerrDataPath(item);
        }

        /// <summary>
        /// Create a link to the themerr database.
        /// </summary>
        /// <param name="tmdbId">The tmdb id.</param>
        /// <param name="dbType">The database type.</param>
        /// <returns>The themerr database link.</returns>
        public static string CreateThemerrDbLink(string tmdbId, string dbType)
        {
            return $"https://app.lizardbyte.dev/ThemerrDB/{dbType}/themoviedb/{tmdbId}.json";
        }

        /// <summary>
        /// Get ThemerrDB issue url.
        ///
        /// This url can be used to easily add/edit theme songs in ThemerrDB.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>The ThemerrDB issue url.</returns>
        public static string GetIssueUrl(BaseItem item)
        {
            string issueBaseTitle = item switch
            {
                Movie _ => "MOVIE",
                Series _ => "TV SHOW",
                _ => null,
            };

            string tmdbEndpoint = item switch
            {
                Movie _ => "movie",
                Series _ => "tv",
                _ => null,
            };

            // return if either is null
            if (string.IsNullOrEmpty(issueBaseTitle) || string.IsNullOrEmpty(tmdbEndpoint))
            {
                return null;
            }

            // url components
            string issueBase = $"https://github.com/LizardByte/ThemerrDB/issues/new?assignees=&labels=request-theme&template=theme.yml&title=[{issueBaseTitle}]:%20";
            string databaseBase = $"https://www.themoviedb.org/{tmdbEndpoint}/";

            var urlEncodedName = Uri.EscapeDataString(item.Name);
            var year = item.ProductionYear;
            var tmdbId = GetTmdbId(item);

            var issueUrl = $"{issueBase}{urlEncodedName}%20({year})&database_url={databaseBase}{tmdbId}";
            return issueUrl;
        }

        /// <summary>
        /// Get the current theme hash of a file.
        /// </summary>
        /// <param name="filePath">The file path.</param>
        /// <returns>The SHA-256 hash of the file.</returns>
        public static string GetThemeHash(string filePath)
        {
            return ThemerrThemeHasher.ComputeHash(filePath);
        }

        /// <summary>
        /// Run the task, asynchronously.
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        public static Task RunAsync()
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Save a mp3 file from a YouTube video url.
        /// </summary>
        /// <param name="destination">The destination path.</param>
        /// <param name="videoUrl">The YouTube video url.</param>
        /// <returns>True if the file was saved successfully, false otherwise.</returns>
        public async Task<bool> SaveMp3(string destination, string videoUrl)
        {
            // Download next to the destination and move it into place only once a file was
            // actually written, so a video with no audio stream never counts as a download
            // and never touches a theme that is already there.
            // Unique per call: two overlapping saves of the same theme never share a temp file.
            var tempPath = destination + "." + Guid.NewGuid().ToString("N") + ".themerr-download.tmp";
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }

                await _youtubeClientWrapper.DownloadAudioAsync(videoUrl, tempPath);
                if (!File.Exists(tempPath))
                {
                    // YouTube returned no audio stream, so nothing was written.
                    _logger.LogWarning("No audio stream downloaded from {VideoUrl}; {Destination} was left unchanged", videoUrl, destination);
                    return false;
                }

                File.Move(tempPath, destination, overwrite: true);
                return true;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to download {VideoUrl} to {Destination}", videoUrl, destination);
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (IOException e)
                {
                    _logger.LogWarning(e, "Unable to remove temporary download {TempPath}", tempPath);
                }
            }
        }

        /// <summary>
        /// Get all supported items from the library that have a tmdb id.
        /// </summary>
        /// <returns>List of <see cref="BaseItem"/> objects.</returns>
        public IEnumerable<BaseItem> GetTmdbItemsFromLibrary()
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[]
                {
                    BaseItemKind.Movie,
                    BaseItemKind.Series,
                },
                IsVirtualItem = false,
                Recursive = true,
                HasTmdbId = true,
            });

            var itemList = new List<BaseItem>();
            if (items == null || items.Count == 0)
            {
                return itemList;
            }

            itemList.AddRange(items.Where(item => item is Movie or Series));

            return itemList;
        }

        /// <summary>
        /// Enumerate through all supported items in the library and downloads their theme songs as required.
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        public Task UpdateAll()
        {
            return UpdateAll(null, CancellationToken.None);
        }

        /// <summary>
        /// Enumerate through all supported items in the library and downloads their theme songs as required.
        /// Stops between items once <paramref name="cancellationToken"/> is cancelled (for example when the
        /// scheduled task is cancelled or reaches its max run time).
        /// </summary>
        /// <param name="progress">Receives the percentage of library items processed; may be null.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        public async Task UpdateAll(IProgress<double> progress, CancellationToken cancellationToken)
        {
            if (TryGetOrStartInitialMigrationUpdateTask(out var initialUpdateTask))
            {
                // The first update after a migration is shared by every caller and keeps running on its own.
                await initialUpdateTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                progress?.Report(100);
                return;
            }

            await UpdateAllCore(progress, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Starts the first database migration update when the sqlite database was just created.
        /// </summary>
        public void StartInitialMigrationUpdate()
        {
            TryGetOrStartInitialMigrationUpdateTask(out _);
        }

        /// <summary>
        /// Synchronizes supported TMDB-backed library items into sqlite.
        /// </summary>
        /// <returns>The synchronized sqlite rows.</returns>
        public async Task<IReadOnlyList<ThemerrMediaItem>> SyncLibraryItems()
        {
            if (TryGetOrStartInitialMigrationUpdateTask(out var initialUpdateTask))
            {
                await initialUpdateTask.ConfigureAwait(false);
                return _themerrRepository.GetAll();
            }

            var results = new List<ThemerrMediaItem>();
            foreach (var item in GetTmdbItemsFromLibrary())
            {
                var synced = await SyncLibraryItem(item).ConfigureAwait(false);
                if (synced != null)
                {
                    results.Add(synced);
                }
            }

            return results
                .OrderBy(m => m.ItemName)
                .ThenBy(m => m.ProductionYear)
                .ThenBy(m => m.ItemType)
                .ToList();
        }

        /// <summary>
        /// Synchronizes one supported TMDB-backed library item into sqlite.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>The synchronized sqlite row when the item is supported; otherwise, null.</returns>
        public Task<ThemerrMediaItem> SyncLibraryItem(BaseItem item)
        {
            return SyncLibraryItem(item, CancellationToken.None);
        }

        /// <summary>
        /// Synchronizes one supported TMDB-backed library item into sqlite.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <param name="cancellationToken">Cancels the ThemerrDB lookup.</param>
        /// <returns>The synchronized sqlite row when the item is supported; otherwise, null.</returns>
        public async Task<ThemerrMediaItem> SyncLibraryItem(BaseItem item, CancellationToken cancellationToken)
        {
            var dbType = ThemerrDbType.Get(item);
            if (string.IsNullOrEmpty(dbType) || string.IsNullOrEmpty(GetTmdbId(item)))
            {
                return null;
            }

            var themePath = GetThemePath(item);
            var existingData = _themerrRepository.Get(item, themePath);
            MigrateLegacyThemerrData(item, themePath, existingData);

            existingData = _themerrRepository.Get(item, themePath);
            var availability = await GetThemerrDbAvailability(item, dbType, existingData, cancellationToken).ConfigureAwait(false);

            return SaveTrackedItem(
                item,
                themePath,
                existingData,
                availability.InThemerrDb,
                availability.YoutubeThemeUrl,
                availability.CheckedUtc);
        }

        /// <summary>
        /// Returns all items currently tracked in the database, sorted for display.
        /// </summary>
        /// <returns>All tracked media items.</returns>
        public IReadOnlyList<ThemerrMediaItem> GetAllTrackedItems()
        {
            return _themerrRepository.GetAll();
        }

        /// <summary>
        /// Download the theme song for a media item if it doesn't already exist.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>A task that represents the asynchronous theme processing operation.</returns>
        public async Task ProcessItemTheme(BaseItem item)
        {
            await ProcessItemTheme(item, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Download the theme song for a media item if it doesn't already exist.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <param name="cancellationToken">Cancels the ThemerrDB lookup.</param>
        /// <returns>A task that represents the asynchronous theme processing operation.</returns>
        public async Task ProcessItemTheme(BaseItem item, CancellationToken cancellationToken)
        {
            var dbType = ThemerrDbType.Get(item);

            if (string.IsNullOrEmpty(dbType))
            {
                return;
            }

            var themePath = GetThemePath(item);
            var existingThemerrData = _themerrRepository.Get(item, themePath);
            MigrateLegacyThemerrData(item, themePath, existingThemerrData);
            existingThemerrData = _themerrRepository.Get(item, themePath);

            if (!ContinueDownload(item, themePath))
            {
                await SyncLibraryItem(item, cancellationToken).ConfigureAwait(false);
                return;
            }

            var existingYoutubeThemeUrl = existingThemerrData?.YoutubeThemeUrl;
            var hasCurrentThemeHash = HasCurrentThemeHash(existingThemerrData);

            var availability = await GetThemerrDbAvailability(item, dbType, existingThemerrData, cancellationToken).ConfigureAwait(false);
            var youtubeThemeUrl = availability.YoutubeThemeUrl;
            var existingThemePath = GetExistingThemePath(item, themePath);

            // skip if no YouTube theme url in ThemerrDB or
            // if the YouTube themes match AND the current theme hash is known
            if (string.IsNullOrEmpty(youtubeThemeUrl) ||
                (youtubeThemeUrl == existingYoutubeThemeUrl &&
                 hasCurrentThemeHash &&
                 !string.IsNullOrEmpty(existingThemePath)))
            {
                SaveTrackedItem(
                    item,
                    themePath,
                    existingThemerrData,
                    availability.InThemerrDb,
                    availability.YoutubeThemeUrl,
                    availability.CheckedUtc);
                return;
            }

            var successMp3 = await SaveMp3(themePath, youtubeThemeUrl).ConfigureAwait(false);
            if (!successMp3)
            {
                return;
            }

            SaveThemerrData(item, themePath, youtubeThemeUrl, availability.CheckedUtc);
            try
            {
                await item.RefreshMetadata(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to refresh metadata for {ItemName}", item.Name);
            }
        }

        /// <summary>
        /// Get the theme provider.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>The theme provider.</returns>
        public async Task<string> GetThemeProvider(BaseItem item)
        {
            return (await SyncLibraryItem(item).ConfigureAwait(false))?.ThemeProvider;
        }

        /// <summary>
        /// Check if an item has an entry in the ThemerrDB database.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>True if the item exists in ThemerrDB, false otherwise.</returns>
        public async Task<bool> IsInThemerrDb(BaseItem item)
        {
            return (await SyncLibraryItem(item).ConfigureAwait(false))?.InThemerrDb == true;
        }

        /// <summary>
        /// Check if the theme song should be downloaded.
        ///
        /// Various checks are performed to determine if the theme song should be downloaded.
        /// </summary>
        /// <param name="themePath">The path to the theme song.</param>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>True to continue with downloaded, false otherwise.</returns>
        public bool ContinueDownload(BaseItem item, string themePath)
        {
            var themerrData = _themerrRepository.Get(item, themePath);
            var existingThemePath = GetExistingThemePath(item, themePath);
            var themeExists = !string.IsNullOrEmpty(existingThemePath);

            if (!themeExists)
            {
                // There is no current theme file, so Themerr may download one.
                return true;
            }

            if (themerrData == null || themerrData.ThemeProvider != ThemerrThemeProvider.Themerr)
            {
                // The theme is user supplied, so don't overwrite it.
                return false;
            }

            if (!HasCurrentThemeHash(themerrData))
            {
                return false;
            }

            // check if the theme hash matches what is in the themerr data file
            var themeHash = GetThemeHash(existingThemePath);

            // if hashes match, theme is supplied by themerr, otherwise it is user supplied
            return string.Equals(themeHash, themerrData.ThemeHash, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Replace a user-supplied theme with the ThemerrDB version.
        /// Always fetches the latest URL from ThemerrDB, falling back to the stored URL on failure.
        /// </summary>
        /// <param name="itemId">The Jellyfin item ID.</param>
        /// <returns>True if the theme was replaced successfully; otherwise false.</returns>
        public async Task<bool> ReplaceWithThemerrTheme(Guid itemId)
        {
            var item = _libraryManager.GetItemById(itemId);
            if (item == null)
            {
                _logger.LogWarning("ReplaceWithThemerrTheme: item not found for ID {ItemId}", itemId);
                return false;
            }

            var themePath = GetThemePath(item);
            if (string.IsNullOrEmpty(themePath))
            {
                return false;
            }

            // Always fetch the latest URL from ThemerrDB (null bypasses the 24h cache)
            string youtubeThemeUrl = null;
            DateTime? themerrDbCheckedUtc = null;
            var dbType = ThemerrDbType.Get(item);
            if (!string.IsNullOrEmpty(dbType))
            {
                var availability = await GetThemerrDbAvailability(item, dbType, null).ConfigureAwait(false);
                youtubeThemeUrl = availability.YoutubeThemeUrl;
                themerrDbCheckedUtc = availability.CheckedUtc;
            }

            // Fall back to stored URL when ThemerrDB has no entry or is unreachable
            if (string.IsNullOrEmpty(youtubeThemeUrl))
            {
                var existingData = _themerrRepository.Get(item, themePath);
                youtubeThemeUrl = existingData?.YoutubeThemeUrl;
            }

            if (string.IsNullOrEmpty(youtubeThemeUrl))
            {
                _logger.LogWarning("ReplaceWithThemerrTheme: no YouTube URL found for {ItemName}", item.Name);
                return false;
            }

            var backupPath = Path.Combine(Path.GetDirectoryName(themePath), "theme.backup.mp3");
            var backupCreated = false;
            if (ThemerrPlugin.Instance?.Configuration.BackupUserSuppliedTheme == true && File.Exists(themePath))
            {
                _logger.LogInformation("ReplaceWithThemerrTheme: Backing up existing theme for {ItemName}", item.Name);
                File.Move(themePath, backupPath, overwrite: true);
                backupCreated = true;
            }

            _logger.LogInformation("ReplaceWithThemerrTheme: Starting mp3 save {ItemName}", item.Name);
            var success = await SaveMp3(themePath, youtubeThemeUrl).ConfigureAwait(false);
            if (!success)
            {
                if (backupCreated && File.Exists(backupPath))
                {
                    File.Move(backupPath, themePath, overwrite: true);
                }

                return false;
            }

            _logger.LogInformation("ReplaceWithThemerrTheme: Saving Themerr Data for {ItemName}", item.Name);
            SaveThemerrData(item, themePath, youtubeThemeUrl, themerrDbCheckedUtc);

            try
            {
                _logger.LogInformation("ReplaceWithThemerrTheme: Refresh MetaData for {ItemName}", item.Name);
                await item.RefreshMetadata(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to refresh metadata for {ItemName}", item.Name);
            }

            return true;
        }

        /// <summary>
        /// Migrate a legacy themerr.json file to sqlite.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>True if a legacy file was migrated; otherwise, false.</returns>
        public bool MigrateLegacyThemerrData(BaseItem item)
        {
            var themePath = GetThemePath(item);
            var existingData = _themerrRepository.Get(item, themePath);
            return MigrateLegacyThemerrData(item, themePath, existingData);
        }

        /// <summary>
        /// Get the YouTube theme url from the themerr database.
        /// </summary>
        /// <param name="themerrDbUrl">The themerr database url.</param>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>The YouTube theme url, or an empty string when there is none or ThemerrDB could not be read.</returns>
        public async Task<string> GetYoutubeThemeUrl(string themerrDbUrl, BaseItem item)
        {
            var lookup = await LookupYoutubeThemeUrl(themerrDbUrl, item).ConfigureAwait(false);
            return lookup.YoutubeThemeUrl ?? string.Empty;
        }

        /// <summary>
        /// Save the themerr data for an item.
        /// </summary>
        /// <param name="item">The Jellyfin media object.</param>
        /// <param name="themePath">The path to the theme song.</param>
        /// <param name="youtubeThemeUrl">The YouTube theme url.</param>
        /// <returns>True if the data was saved successfully, false otherwise.</returns>
        public bool SaveThemerrData(BaseItem item, string themePath, string youtubeThemeUrl)
        {
            return SaveThemerrData(item, themePath, youtubeThemeUrl, DateTime.UtcNow);
        }

        /// <summary>
        /// Cleanup.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases unmanaged and optionally managed resources.
        /// </summary>
        /// <param name="disposing">Whether managed resources should be disposed.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
            }
        }

        private static string GetYoutubeThemeUrlFromJson(string jsonString)
        {
            var jsonData = JObject.Parse(jsonString);
            return jsonData.Value<string>("youtube_theme_url");
        }

        private static string GetCurrentThemeProvider(string existingThemePath, ThemerrMediaItem existingData)
        {
            if (string.IsNullOrEmpty(existingThemePath))
            {
                return existingData?.ThemeProvider == ThemerrThemeProvider.Themerr
                    ? ThemerrThemeProvider.Themerr
                    : null;
            }

            if (existingData == null)
            {
                return ThemerrThemeProvider.User;
            }

            if (existingData.ThemeProvider == ThemerrThemeProvider.User)
            {
                return ThemerrThemeProvider.User;
            }

            if (!HasCurrentThemeHash(existingData))
            {
                return existingData.ThemeProvider == ThemerrThemeProvider.Themerr
                    ? ThemerrThemeProvider.Themerr
                    : ThemerrThemeProvider.User;
            }

            var themeHash = GetThemeHash(existingThemePath);
            return string.Equals(themeHash, existingData.ThemeHash, StringComparison.OrdinalIgnoreCase)
                ? ThemerrThemeProvider.Themerr
                : ThemerrThemeProvider.User;
        }

        private static string GetCurrentThemeHash(
            string themeProvider,
            string existingThemePath,
            ThemerrMediaItem existingData)
        {
            if (themeProvider != ThemerrThemeProvider.Themerr)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(existingThemePath))
            {
                return GetThemeHash(existingThemePath);
            }

            return HasCurrentThemeHash(existingData)
                ? existingData.ThemeHash
                : null;
        }

        private static bool HasCurrentThemeHash(ThemerrMediaItem existingData)
        {
            return existingData != null &&
                !string.IsNullOrEmpty(existingData.ThemeHash) &&
                string.Equals(
                    existingData.ThemeHashAlgorithm,
                    ThemerrThemeHasher.CurrentAlgorithm,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMatchingMediaDirectory(BaseItem item, string directory)
        {
            static string NormalizeMediaName(string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return string.Empty;
                }

                return new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            }

            var directoryName = System.IO.Path.GetFileName(directory);
            var normalizedDirectoryName = NormalizeMediaName(directoryName);
            var normalizedItemName = NormalizeMediaName(item.Name);

            if (string.IsNullOrEmpty(normalizedDirectoryName) ||
                string.IsNullOrEmpty(normalizedItemName) ||
                !normalizedDirectoryName.Contains(normalizedItemName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return item.ProductionYear == null ||
                normalizedDirectoryName.Contains(item.ProductionYear.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        private static void AddThemerrDataPathFromMatchingChildDirectory(
            List<string> paths,
            BaseItem item,
            string rootDirectory)
        {
            if (string.IsNullOrEmpty(rootDirectory) || !System.IO.Directory.Exists(rootDirectory))
            {
                return;
            }

            paths.AddRange(
                System.IO.Directory.EnumerateDirectories(rootDirectory)
                    .Where(directory => IsMatchingMediaDirectory(item, directory))
                    .Select(directory => System.IO.Path.Combine(directory, "themerr.json")));
        }

        /// <summary>
        /// Called when the plugin is loaded.
        /// </summary>
        private void OnTimerElapsed()
        {
            // Stop the timer until next update
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private bool SaveThemerrData(
            BaseItem item,
            string themePath,
            string youtubeThemeUrl,
            DateTime? inThemerrDbCheckedUtc)
        {
            if (string.IsNullOrEmpty(themePath) || !File.Exists(themePath))
            {
                // No theme file, so there is nothing to hash and nothing to record.
                _logger.LogWarning("Theme file {ThemePath} does not exist; not saving themerr data for {ItemName}", themePath, item.Name);
                return false;
            }

            try
            {
                var timestampUtc = DateTime.UtcNow;
                _themerrRepository.Save(
                    item,
                    new ThemerrMediaItemSaveOptions
                    {
                        ThemePath = themePath,
                        ThemeHash = GetThemeHash(themePath),
                        ThemeHashAlgorithm = ThemerrThemeHasher.CurrentAlgorithm,
                        YoutubeThemeUrl = youtubeThemeUrl,
                        DownloadedTimestampUtc = timestampUtc,
                        ThemeProvider = ThemerrThemeProvider.Themerr,
                        InThemerrDb = true,
                        InThemerrDbCheckedUtc = inThemerrDbCheckedUtc,
                        IssueUrl = GetIssueUrl(item),
                    });
                return true;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to save themerr data to sqlite database");
                return false;
            }
        }

        private async Task UpdateAllCore(IProgress<double> progress = null, CancellationToken cancellationToken = default)
        {
            var items = GetTmdbItemsFromLibrary().ToList();
            for (var i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = items[i];
                try
                {
                    await ProcessItemTheme(item, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _logger?.LogError(e, "Failed to update the theme song for {ItemName}; continuing with the next item", item.Name);
                }

                progress?.Report(100.0 * (i + 1) / items.Count);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(100);
        }

        private bool TryGetOrStartInitialMigrationUpdateTask(out Task initialUpdateTask)
        {
            var databasePath = _themerrRepository.DatabasePath;
            var databaseCreatedDuringMigration = _themerrRepository.DatabaseCreatedDuringMigration;
            var themeHashMigrationRequired = _themerrRepository.ThemeHashMigrationRequired;
            initialUpdateTask = null;

            lock (InitialUpdateLock)
            {
                if (databaseCreatedDuringMigration || themeHashMigrationRequired)
                {
                    InitialUpdateRequiredDatabasePaths.Add(databasePath);
                }

                if (InitialUpdateCompletedDatabasePaths.Contains(databasePath))
                {
                    return false;
                }

                if (InitialUpdateTasks.TryGetValue(databasePath, out var existingInitialUpdateTask))
                {
                    initialUpdateTask = existingInitialUpdateTask;
                    return true;
                }

                if (!InitialUpdateRequiredDatabasePaths.Contains(databasePath))
                {
                    return false;
                }

                initialUpdateTask = Task.Run(async () =>
                {
                    await UpdateAllCore().ConfigureAwait(false);
                });

                InitialUpdateTasks[databasePath] = initialUpdateTask;
                _ = initialUpdateTask.ContinueWith(
                    completedTask =>
                    {
                        lock (InitialUpdateLock)
                        {
                            InitialUpdateTasks.Remove(databasePath);
                            if (completedTask.IsCompletedSuccessfully)
                            {
                                InitialUpdateRequiredDatabasePaths.Remove(databasePath);
                                InitialUpdateCompletedDatabasePaths.Add(databasePath);
                                return;
                            }
                        }

                        _ = completedTask.Exception;
                    },
                    TaskScheduler.Default);

                return true;
            }
        }

        private ThemerrMediaItem SaveTrackedItem(
            BaseItem item,
            string themePath,
            ThemerrMediaItem existingData,
            bool? inThemerrDb,
            string youtubeThemeUrl,
            DateTime? inThemerrDbCheckedUtc)
        {
            var existingThemePath = GetExistingThemePath(item, themePath);
            var themeProvider = GetCurrentThemeProvider(existingThemePath, existingData);
            var themeHash = GetCurrentThemeHash(themeProvider, existingThemePath, existingData);
            var downloadedTimestampUtc = existingData?.DownloadedTimestampUtc;
            if (themeProvider != ThemerrThemeProvider.Themerr)
            {
                downloadedTimestampUtc = null;
            }

            return _themerrRepository.Save(
                item,
                new ThemerrMediaItemSaveOptions
                {
                    ThemePath = themePath,
                    ThemeHash = themeHash,
                    ThemeHashAlgorithm = themeHash == null ? null : ThemerrThemeHasher.CurrentAlgorithm,
                    YoutubeThemeUrl = youtubeThemeUrl,
                    DownloadedTimestampUtc = downloadedTimestampUtc,
                    ThemeProvider = themeProvider,
                    InThemerrDb = inThemerrDb,
                    InThemerrDbCheckedUtc = inThemerrDbCheckedUtc,
                    IssueUrl = GetIssueUrl(item),
                });
        }

        /// <summary>
        /// Look up the YouTube theme url in ThemerrDB.
        /// A request, HTTP status or parse failure is logged and reported as a failed lookup,
        /// so one bad response never stops a whole library run.
        /// </summary>
        /// <param name="themerrDbUrl">The themerr database url.</param>
        /// <param name="item">The Jellyfin media object.</param>
        /// <returns>The lookup result.</returns>
        private async Task<ThemerrDbLookup> LookupYoutubeThemeUrl(
            string themerrDbUrl,
            BaseItem item,
            CancellationToken cancellationToken = default)
        {
            try
            {
                using var response = await _httpClient.GetAsync(themerrDbUrl, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    _logger?.LogWarning(
                        "ThemerrDB entry not found (404): {ItemName}, contribute:\n  {IssueUrl}",
                        item.Name,
                        GetIssueUrl(item));
                    return ThemerrDbLookup.Found(string.Empty);
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger?.LogWarning(
                        "ThemerrDB returned HTTP {StatusCode} for {ItemName}; skipping it this run",
                        (int)response.StatusCode,
                        item.Name);
                    return ThemerrDbLookup.Failed;
                }

                var jsonString = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return ThemerrDbLookup.Found(GetYoutubeThemeUrlFromJson(jsonString) ?? string.Empty);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is JsonException || e is InvalidCastException || e is FormatException)
            {
                _logger?.LogWarning(
                    e,
                    "ThemerrDB returned a response that is not valid JSON for {ItemName}; skipping it this run",
                    item.Name);
                return ThemerrDbLookup.Failed;
            }
            catch (Exception e)
            {
                _logger?.LogError(e, "Error retrieving from ThemerrDB: {ItemName}", item.Name);
                return ThemerrDbLookup.Failed;
            }
        }

        private async Task<ThemerrDbAvailability> GetThemerrDbAvailability(
            BaseItem item,
            string dbType,
            ThemerrMediaItem existingData,
            CancellationToken cancellationToken = default)
        {
            var checkedUtc = existingData?.InThemerrDbCheckedUtc;
            if (checkedUtc.HasValue && DateTime.UtcNow - checkedUtc.Value <= ThemerrDbCacheDuration)
            {
                return new ThemerrDbAvailability
                {
                    InThemerrDb = existingData.InThemerrDb,
                    YoutubeThemeUrl = existingData.InThemerrDb ? existingData.YoutubeThemeUrl : null,
                    CheckedUtc = checkedUtc.Value,
                };
            }

            var refreshedUtc = DateTime.UtcNow;
            var tmdbId = GetTmdbId(item);
            if (string.IsNullOrEmpty(tmdbId))
            {
                return new ThemerrDbAvailability
                {
                    InThemerrDb = false,
                    CheckedUtc = refreshedUtc,
                };
            }

            var themerrDbUrl = CreateThemerrDbLink(tmdbId, dbType);
            var lookup = await LookupYoutubeThemeUrl(themerrDbUrl, item, cancellationToken).ConfigureAwait(false);
            if (!lookup.Succeeded)
            {
                // keep the stored availability and its old check time, so the next run retries
                return new ThemerrDbAvailability
                {
                    InThemerrDb = existingData?.InThemerrDb,
                    YoutubeThemeUrl = existingData?.InThemerrDb == true ? existingData.YoutubeThemeUrl : null,
                    CheckedUtc = null,
                };
            }

            var youtubeThemeUrl = lookup.YoutubeThemeUrl;
            return new ThemerrDbAvailability
            {
                InThemerrDb = !string.IsNullOrEmpty(youtubeThemeUrl),
                YoutubeThemeUrl = string.IsNullOrEmpty(youtubeThemeUrl) ? null : youtubeThemeUrl,
                CheckedUtc = refreshedUtc,
            };
        }

        private string GetExistingThemePath(BaseItem item, string themePath)
        {
            if (System.IO.File.Exists(themePath))
            {
                return themePath;
            }

            try
            {
                var themeSongs = _themeSongProvider(item);
                if (themeSongs != null && themeSongs.Count > 0 && System.IO.File.Exists(themeSongs[0].Path))
                {
                    return themeSongs[0].Path;
                }
            }
            catch (Exception e) when (e is InvalidOperationException || e is NullReferenceException)
            {
                _logger?.LogDebug(e, "Unable to read theme songs for {ItemName}", item.Name);
            }

            return null;
        }

        private bool MigrateLegacyThemerrData(BaseItem item, string themePath, ThemerrMediaItem existingData)
        {
            return GetLegacyThemerrDataPathCandidates(item, themePath, existingData)
                .Any(themerrDataPath => _themerrRepository.MigrateLegacyData(item, themePath, themerrDataPath));
        }

        private IEnumerable<string> GetLegacyThemerrDataPathCandidates(
            BaseItem item,
            string themePath,
            ThemerrMediaItem existingData)
        {
            static void AddThemerrDataPathFromPath(List<string> pathList, string candidatePath)
            {
                var directory = GetDirectoryCandidate(candidatePath);
                if (string.IsNullOrEmpty(directory))
                {
                    return;
                }

                pathList.Add(System.IO.Path.Combine(directory, "themerr.json"));
            }

            static string GetDirectoryCandidate(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return null;
                }

                if (System.IO.Directory.Exists(path))
                {
                    return path;
                }

                if (System.IO.File.Exists(path) || System.IO.Path.HasExtension(path))
                {
                    return System.IO.Path.GetDirectoryName(path);
                }

                return path;
            }

            var paths = new List<string>
            {
                GetThemerrDataPath(item),
            };

            AddThemerrDataPathFromPath(paths, themePath);
            AddThemerrDataPathFromPath(paths, existingData?.ThemePath);
            AddThemerrDataPathFromPath(paths, existingData?.ItemPath);

            var existingThemePath = GetExistingThemePath(item, themePath);
            AddThemerrDataPathFromPath(paths, existingThemePath);
            AddThemerrDataPathFromMatchingChildDirectory(paths, item, ThemerrMediaPath.GetItemDirectory(item));
            AddThemerrDataPathFromMatchingChildDirectory(paths, item, GetDirectoryCandidate(existingData?.ItemPath));

            return paths
                .Where(path => !string.IsNullOrEmpty(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Stores cached ThemerrDB availability for a media item.
        /// </summary>
        private sealed class ThemerrDbAvailability
        {
            /// <summary>
            /// Gets or sets a value indicating whether ThemerrDB has a theme for this item.
            /// </summary>
            public bool? InThemerrDb { get; set; }

            /// <summary>
            /// Gets or sets the ThemerrDB YouTube theme url.
            /// </summary>
            public string YoutubeThemeUrl { get; set; }

            /// <summary>
            /// Gets or sets when ThemerrDB availability was checked; null keeps the stored check time.
            /// </summary>
            public DateTime? CheckedUtc { get; set; }
        }

        /// <summary>
        /// The result of one ThemerrDB lookup.
        /// </summary>
        private sealed class ThemerrDbLookup
        {
            /// <summary>
            /// A lookup that failed (request, HTTP status or parse error).
            /// </summary>
            public static readonly ThemerrDbLookup Failed = new ThemerrDbLookup();

            /// <summary>
            /// Gets a value indicating whether ThemerrDB answered with a usable response.
            /// </summary>
            public bool Succeeded { get; private init; }

            /// <summary>
            /// Gets the YouTube theme url; empty when ThemerrDB has none, null when the lookup failed.
            /// </summary>
            public string YoutubeThemeUrl { get; private init; }

            /// <summary>
            /// Create a successful lookup result.
            /// </summary>
            /// <param name="youtubeThemeUrl">The YouTube theme url, or an empty string.</param>
            /// <returns>The lookup result.</returns>
            public static ThemerrDbLookup Found(string youtubeThemeUrl)
            {
                return new ThemerrDbLookup
                {
                    Succeeded = true,
                    YoutubeThemeUrl = youtubeThemeUrl,
                };
            }
        }
    }
}
