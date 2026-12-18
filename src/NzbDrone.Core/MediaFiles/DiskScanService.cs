using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.MediaInfo;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.MediaFiles
{
    public interface IDiskScanService
    {
        void Scan(Movie movie);
        string[] GetVideoFiles(string path, bool allDirectories = true);
        string[] GetNonVideoFiles(string path, bool allDirectories = true);
        List<string> FilterPaths(string basePath, IEnumerable<string> paths, bool filterExtras = true);
    }

    public class DiskScanService :
        IDiskScanService,
        IExecute<RescanMovieCommand>
    {
        private const int ListingCacheLimit = 8;

        private readonly IDiskProvider _diskProvider;
        private readonly IMakeImportDecision _importDecisionMaker;
        private readonly IImportApprovedMovie _importApprovedMovies;
        private readonly IConfigService _configService;
        private readonly IMovieService _movieService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IMediaFileTableCleanupService _mediaFileTableCleanupService;
        private readonly IRootFolderService _rootFolderService;
        private readonly IMovieLayoutService _movieLayoutService;
        private readonly IKeptMovieFileRepository _keptMovieFileRepository;
        private readonly IUpdateMediaInfo _updateMediaInfoService;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;
        private readonly object _listingGate = new object();
        private readonly Dictionary<string, FolderListing> _listings = new Dictionary<string, FolderListing>(PathEqualityComparer.Instance);

        public DiskScanService(IDiskProvider diskProvider,
                               IMakeImportDecision importDecisionMaker,
                               IImportApprovedMovie importApprovedMovies,
                               IConfigService configService,
                               IMovieService movieService,
                               IMediaFileService mediaFileService,
                               IMediaFileTableCleanupService mediaFileTableCleanupService,
                               IRootFolderService rootFolderService,
                               IMovieLayoutService movieLayoutService,
                               IKeptMovieFileRepository keptMovieFileRepository,
                               IUpdateMediaInfo updateMediaInfoService,
                               IEventAggregator eventAggregator,
                               Logger logger)
        {
            _diskProvider = diskProvider;
            _importDecisionMaker = importDecisionMaker;
            _importApprovedMovies = importApprovedMovies;
            _configService = configService;
            _movieService = movieService;
            _mediaFileService = mediaFileService;
            _mediaFileTableCleanupService = mediaFileTableCleanupService;
            _rootFolderService = rootFolderService;
            _movieLayoutService = movieLayoutService;
            _keptMovieFileRepository = keptMovieFileRepository;
            _updateMediaInfoService = updateMediaInfoService;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        public void Scan(Movie movie)
        {
            Scan(movie, true);
        }

        private void Scan(Movie movie, bool reuseFolderListing)
        {
            var rootFolder = _rootFolderService.GetBestRootFolderPath(movie.Path);

            var movieFolderExists = _diskProvider.FolderExists(movie.Path);

            if (!movieFolderExists)
            {
                if (!_diskProvider.FolderExists(rootFolder))
                {
                    _logger.Warn("Movie's root folder ({0}) doesn't exist.", rootFolder);
                    _eventAggregator.PublishEvent(new MovieScanSkippedEvent(movie, MovieScanSkippedReason.RootFolderDoesNotExist));
                    return;
                }

                if (_diskProvider.FolderEmpty(rootFolder))
                {
                    _logger.Warn("Movie's root folder ({0}) is empty. Rescan will not update movies as a failsafe.", rootFolder);
                    _eventAggregator.PublishEvent(new MovieScanSkippedEvent(movie, MovieScanSkippedReason.RootFolderIsEmpty));
                    return;
                }
            }

            _logger.ProgressInfo("Scanning disk for {0}", movie.Title);

            if (!movieFolderExists)
            {
                if (_configService.CreateEmptyMovieFolders)
                {
                    if (_configService.DeleteEmptyFolders)
                    {
                        _logger.Debug("Not creating missing movie folder: {0} because delete empty movie folders is enabled", movie.Path);
                    }
                    else
                    {
                        _logger.Debug("Creating missing movie folder: {0}", movie.Path);

                        _diskProvider.CreateFolder(movie.Path);
                        SetPermissions(movie.Path);
                    }
                }
                else
                {
                    _logger.Debug("Movie's folder doesn't exist: {0}", movie.Path);
                }

                CleanMediaFiles(movie, new List<string>());
                CompletedScanning(movie, new List<string>());

                return;
            }

            var videoFilesStopwatch = Stopwatch.StartNew();
            var layout = _movieLayoutService.GetLayout(movie);
            var searchSubfolders = layout == MovieFolderLayout.MovieFolder;
            var filesInFolder = ListFolderOnce(movie.Path, searchSubfolders, reuseFolderListing);
            var mediaFileList = FilterPaths(movie.Path, filesInFolder.Where(file => MediaFileExtensions.Extensions.Contains(Path.GetExtension(file)))).ToList();

            if (layout != MovieFolderLayout.MovieFolder)
            {
                mediaFileList = _movieLayoutService.SelectVideoFiles(movie, mediaFileList);
            }

            videoFilesStopwatch.Stop();
            _logger.Trace("Finished getting movie files for: {0} [{1}]", movie, videoFilesStopwatch.Elapsed);

            CleanMediaFiles(movie, mediaFileList);

            var movieFiles = _mediaFileService.GetFilesByMovie(movie.Id);
            var unmappedFiles = ExcludeKeptFiles(movie, MediaFileService.FilterExistingFiles(mediaFileList, movieFiles, movie));

            var decisionsStopwatch = Stopwatch.StartNew();
            var decisions = _importDecisionMaker.GetImportDecisions(unmappedFiles, movie, false);
            decisionsStopwatch.Stop();
            _logger.Trace("Import decisions complete for: {0} [{1}]", movie, decisionsStopwatch.Elapsed);
            _importApprovedMovies.Import(decisions, false);

            // Update existing files that have a different file size
            var fileInfoStopwatch = Stopwatch.StartNew();
            var filesToUpdate = new List<MovieFile>();

            foreach (var file in movieFiles)
            {
                var path = Path.Combine(movie.Path, file.RelativePath);
                var fileSize = _diskProvider.GetFileSize(path);

                if (file.Size == fileSize)
                {
                    continue;
                }

                file.Size = fileSize;

                if (!_updateMediaInfoService.Update(file, movie))
                {
                    filesToUpdate.Add(file);
                }
            }

            // Update any files that had a file size change, but didn't get media info updated.
            if (filesToUpdate.Any())
            {
                _mediaFileService.Update(filesToUpdate);
            }

            fileInfoStopwatch.Stop();
            _logger.Trace("Reprocessing existing files complete for: {0} [{1}]", movie, decisionsStopwatch.Elapsed);

            var possibleExtraFiles = FilterPaths(movie.Path, filesInFolder.Where(file => !MediaFileExtensions.Extensions.Contains(Path.GetExtension(file))));

            if (layout != MovieFolderLayout.MovieFolder)
            {
                possibleExtraFiles = _movieLayoutService.SelectExtraFiles(movie, possibleExtraFiles, mediaFileList);
            }

            RemoveEmptyMovieFolder(movie);
            CompletedScanning(movie, possibleExtraFiles);
        }

        private List<string> ExcludeKeptFiles(Movie movie, List<string> files)
        {
            var kept = _keptMovieFileRepository.GetByMovieId(movie.Id);

            if (kept == null || kept.Count == 0 || files == null || files.Count == 0)
            {
                return files ?? new List<string>();
            }

            var keptPaths = new HashSet<string>(
                kept.Select(file => file.Path).Where(path => path.IsNotNullOrWhiteSpace()),
                PathEqualityComparer.Instance);

            var remaining = files.Where(file => !keptPaths.Contains(file)).ToList();

            if (remaining.Count != files.Count)
            {
                _logger.Debug("Leaving {0} kept original file(s) untracked for {1}", files.Count - remaining.Count, movie);
            }

            return remaining;
        }

        private void CleanMediaFiles(Movie movie, List<string> mediaFileList)
        {
            _logger.Debug("{0} Cleaning up media files in DB", movie);
            _mediaFileTableCleanupService.Clean(movie, mediaFileList);
        }

        private void CompletedScanning(Movie movie, List<string> possibleExtraFiles)
        {
            _logger.Info("Completed scanning disk for {0}", movie.Title);
            _eventAggregator.PublishEvent(new MovieScannedEvent(movie, possibleExtraFiles));
        }

        private string[] ListFolderOnce(string path, bool allDirectories, bool reuseFolderListing)
        {
            if (reuseFolderListing)
            {
                lock (_listingGate)
                {
                    if (_listings.TryGetValue(path, out var cached) &&
                        cached.Recursive == allDirectories &&
                        DateTime.UtcNow - cached.Utc < TimeSpan.FromMinutes(2))
                    {
                        _logger.Trace("Reusing the directory listing for {0}", path);
                        return cached.Files;
                    }
                }
            }

            _logger.Debug("Scanning '{0}' for movie files", path);
            var files = _diskProvider.GetFiles(path, allDirectories)?.ToArray() ?? Array.Empty<string>();

            lock (_listingGate)
            {
                _listings[path] = new FolderListing
                {
                    Recursive = allDirectories,
                    Files = files,
                    Utc = DateTime.UtcNow
                };

                if (_listings.Count > ListingCacheLimit)
                {
                    string oldestKey = null;
                    var oldestUtc = DateTime.MaxValue;

                    foreach (var entry in _listings)
                    {
                        if (entry.Key.PathEquals(path))
                        {
                            continue;
                        }

                        if (entry.Value.Utc < oldestUtc)
                        {
                            oldestUtc = entry.Value.Utc;
                            oldestKey = entry.Key;
                        }
                    }

                    if (oldestKey != null)
                    {
                        _listings.Remove(oldestKey);
                    }
                }
            }

            return files;
        }

        private sealed class FolderListing
        {
            public bool Recursive { get; set; }
            public string[] Files { get; set; }
            public DateTime Utc { get; set; }
        }

        public string[] GetVideoFiles(string path, bool allDirectories = true)
        {
            _logger.Debug("Scanning '{0}' for video files", path);

            var filesOnDisk = _diskProvider.GetFiles(path, allDirectories).ToList();

            var mediaFileList = filesOnDisk.Where(file => MediaFileExtensions.Extensions.Contains(Path.GetExtension(file)))
                                           .ToList();

            _logger.Trace("{0} files were found in {1}", filesOnDisk.Count, path);
            _logger.Debug("{0} video files were found in {1}", mediaFileList.Count, path);

            return mediaFileList.ToArray();
        }

        public string[] GetNonVideoFiles(string path, bool allDirectories = true)
        {
            _logger.Debug("Scanning '{0}' for non-video files", path);

            var filesOnDisk = _diskProvider.GetFiles(path, allDirectories).ToList();

            var mediaFileList = filesOnDisk.Where(file => !MediaFileExtensions.Extensions.Contains(Path.GetExtension(file)))
                                           .ToList();

            _logger.Trace("{0} files were found in {1}", filesOnDisk.Count, path);
            _logger.Debug("{0} non-video files were found in {1}", mediaFileList.Count, path);

            return mediaFileList.ToArray();
        }

        public List<string> FilterPaths(string basePath, IEnumerable<string> paths, bool filterExtras = true)
        {
            return paths.Where(path => !MovieLibraryPathFilter.ShouldIgnore(basePath, path, filterExtras)).ToList();
        }

        private void SetPermissions(string path)
        {
            if (!_configService.SetPermissionsLinux)
            {
                return;
            }

            try
            {
                _diskProvider.SetPermissions(path, _configService.ChmodFolder, _configService.ChownGroup);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to apply permissions to: " + path);
                _logger.Debug(ex, ex.Message);
            }
        }

        private void RemoveEmptyMovieFolder(Movie movie)
        {
            if (_configService.DeleteEmptyFolders)
            {
                var path = movie.Path;
                var rootFolder = _rootFolderService.GetBestRootFolderPath(path);
                var layout = _movieLayoutService.GetLayout(movie);

                // A flat movie's folder is the root. Never delete it, even when this movie has no files left.
                if (layout != MovieFolderLayout.MovieFolder && path.PathEquals(rootFolder))
                {
                    return;
                }

                _diskProvider.RemoveEmptySubfolders(path);

                if (layout == MovieFolderLayout.MovieFolder && _diskProvider.FolderEmpty(path))
                {
                    _diskProvider.DeleteFolder(path, true);
                }
            }
        }

        public void Execute(RescanMovieCommand message)
        {
            if (message.MovieId.HasValue)
            {
                var movie = _movieService.GetMovie(message.MovieId.Value);

                // Refresh All reuses one listing so a flat library is not read once per movie.
                // A single-movie rescan has to read the folder now. The cached listing can
                // predate a file that has just been written, and cleanup would then drop the
                // old file without importing the new one.
                Scan(movie, false);
            }
            else
            {
                var allMovies = _movieService.GetAllMovies();

                foreach (var movie in allMovies)
                {
                    Scan(movie, true);
                }
            }
        }
    }
}
