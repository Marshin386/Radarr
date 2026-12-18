using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport.Manual;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.MovieImport.Manual
{
    [TestFixture]
    public class ManualImportServiceFixture : CoreTest<ManualImportService>
    {
        [Test]
        public void should_return_the_replacement_when_the_tracked_file_is_gone()
        {
            var folder = @"C:\Movies\Flat".AsOsAgnostic();
            var missing = Path.Combine(folder, "Example_2020.mp4");
            var present = Path.Combine(folder, "Other (2019).mkv");
            var replacement = Path.Combine(folder, "Example_2020.mkv");
            var movie = new Movie { Id = 7, Title = "Example", Year = 2020, Path = folder };

            Mocker.GetMock<IMovieService>()
                  .Setup(service => service.GetMovie(movie.Id))
                  .Returns(movie);

            Mocker.GetMock<IMediaFileService>()
                  .Setup(service => service.GetFilesByMovie(movie.Id))
                  .Returns(new List<MovieFile>
                  {
                      new MovieFile { Id = 3, RelativePath = "Example_2020.mp4" },
                      new MovieFile { Id = 4, RelativePath = "Other (2019).mkv" }
                  });

            Mocker.GetMock<IDiskProvider>()
                  .Setup(disk => disk.FileExists(missing))
                  .Returns(false);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(disk => disk.FileExists(present))
                  .Returns(true);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(disk => disk.GetFileSize(present))
                  .Returns(50);

            Mocker.GetMock<IDiskProvider>()
                  .Setup(disk => disk.GetFileSize(replacement))
                  .Returns(1234);

            Mocker.GetMock<IDiskScanService>()
                  .Setup(service => service.GetVideoFiles(folder, true))
                  .Returns(new[] { present, replacement });

            Mocker.GetMock<IDiskScanService>()
                  .Setup(service => service.FilterPaths(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<bool>()))
                  .Returns((string basePath, IEnumerable<string> paths, bool filterExtras) => paths.ToList());

            var items = Subject.GetMediaFiles(movie.Id);

            items.Should().HaveCount(2);
            items.Should().ContainSingle(item => item.Path == present && item.MovieFileId == 4);
            items.Should().ContainSingle(item => item.Path == replacement && item.MovieFileId == null && item.Size == 1234);
            items.Should().NotContain(item => item.Path == missing);

            Mocker.GetMock<IDiskProvider>()
                  .Verify(disk => disk.GetFileSize(missing), Times.Never());

            Mocker.GetMock<IMediaFileService>()
                  .Verify(service => service.Delete(It.IsAny<MovieFile>(), It.IsAny<DeleteMediaFileReason>()), Times.Never());
        }
    }
}
