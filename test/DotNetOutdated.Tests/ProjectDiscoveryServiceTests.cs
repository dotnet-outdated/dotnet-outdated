using DotNetOutdated.Core.Exceptions;
using DotNetOutdated.Core.Resources;
using DotNetOutdated.Core.Services;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using Xunit;
using XFS = System.IO.Abstractions.TestingHelpers.MockUnixSupport;

namespace DotNetOutdated.Tests
{
    public class ProjectDiscoveryServiceTests
    {
        private readonly string _nonProjectFile = XFS.Path(@"c:\path\file.txt");
        private readonly string _fileBasedApp = XFS.Path(@"c:\path\app.cs");
        private readonly string _looseFileBasedApp = XFS.Path(@"c:\path\scripts\app.cs");
        private readonly string _looseNonFileBasedApp = XFS.Path(@"c:\path\scripts\ignored.cs");
        private readonly string _projectConeFileBasedApp = XFS.Path(@"c:\path\sub\script.cs");
        private readonly string _path = XFS.Path(@"c:\path");
        private readonly string _project1 = XFS.Path(@"c:\path\project1.csproj");
        private readonly string _project2 = XFS.Path(@"c:\path\project2.csproj");
        private readonly string _project3 = XFS.Path(@"c:\path\project3.fsproj");
        private readonly string _project4 = XFS.Path(@"c:\path\sub\project4.csproj");
        private readonly string _solution1 = XFS.Path(@"c:\path\solution1.sln");
        private readonly string _solution2 = XFS.Path(@"c:\path\solution2.sln");
        private readonly string _solutionX1 = XFS.Path(@"c:\path\solution1.slnx");
        private readonly string _solutionFilter1 = XFS.Path(@"c:\path\solution1.slnf");
        private readonly string _someOtherPath = XFS.Path(@"c:\another_path");

        [Fact]
        public void CanCreateFiles1()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project1, Singletons.NullObject},
                { _project3, Singletons.NullObject},
                { _project4, Singletons.NullObject}
            }, _path);

            // Act

            // Assert
            Assert.True(fileSystem.File.GetAttributes(_path).HasFlag(FileAttributes.Directory));

            var projects = fileSystem.Directory.GetFiles(_path, "*.csproj", SearchOption.AllDirectories)
                .ToList();
            Assert.Equal(2, projects.Count);
        }

        [Fact]
        public void CanCreateFiles2()
        {
            // Arrange
            var fileSystem = new MockFileSystem();
            fileSystem.AddFile(_project1, Singletons.NullObject);
            fileSystem.AddFile(_project2, Singletons.NullObject);
            fileSystem.AddFile(_project3, Singletons.NullObject);

            // Act

            // Assert
            Assert.True(fileSystem.File.GetAttributes(_path).HasFlag(FileAttributes.Directory));

            var projects = fileSystem.Directory.GetFiles(_path, "*.csproj", SearchOption.AllDirectories)
                .ToList();
            Assert.Equal(2, projects.Count);
        }

        [Fact]
        public void MultipleProjectsRecursiveReturnsProjects()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project1, Singletons.NullObject},
                { _project3, Singletons.NullObject},
                { _project4, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act

            // Assert
            var projects = projectDiscoveryService.DiscoverProjects(_path, true);
            Assert.Equal(3, projects.Count);
        }

        [Fact]
        public void MultipleProjectsThrows()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project1, Singletons.NullObject},
                { _project2, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act

            // Assert
            Assert.Throws<CommandValidationException>(() => projectDiscoveryService.DiscoverProjects(_path));
        }

        [Fact]
        public void MultipleSolutionsThrows()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _solution1, Singletons.NullObject},
                { _solution2, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act

            // Assert
            Assert.Throws<CommandValidationException>(() => projectDiscoveryService.DiscoverProjects(_path));
        }

        [Fact]
        public void NonExistentPathThrows()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), _someOtherPath);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act

            // Assert
            var exception = Assert.Throws<CommandValidationException>(() => projectDiscoveryService.DiscoverProjects(_path));
            Assert.Equal(string.Format(CultureInfo.InvariantCulture, ValidationErrorMessages.DirectoryOrFileDoesNotExist, _path), exception.Message);
        }

        [Fact]
        public void NonSolutionThrows()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                {_nonProjectFile, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act

            // Assert
            Assert.Throws<CommandValidationException>(() => projectDiscoveryService.DiscoverProjects(_nonProjectFile));
        }

        [Fact]
        public void FileBasedAppReturnsFile()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _fileBasedApp, new MockFileData("Console.WriteLine();")}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            string project = projectDiscoveryService.DiscoverProjects(_fileBasedApp).Single();

            // Assert
            Assert.Equal(_fileBasedApp, project);
        }

        [Fact]
        public void RecursiveDoesNotIncludeLooseShebangFileBasedAppsByDefault()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project4, Singletons.NullObject},
                { _looseFileBasedApp, new MockFileData("#!/usr/bin/env dotnet\n#:package Humanizer@2.14.1")}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            var projects = projectDiscoveryService.DiscoverProjects(_path, true);

            // Assert
            Assert.DoesNotContain(_looseFileBasedApp, projects);
            Assert.Contains(_project4, projects);
        }

        [Fact]
        public void RecursiveIncludesLooseShebangFileBasedAppsWhenEnabled()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project4, Singletons.NullObject},
                { _looseFileBasedApp, new MockFileData("#!/usr/bin/env dotnet\n#:package Humanizer@2.14.1")},
                { _looseNonFileBasedApp, new MockFileData("#:package Humanizer@2.14.1")},
                { _projectConeFileBasedApp, new MockFileData("#!/usr/bin/env dotnet\n#:package Humanizer@2.14.1")}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            var projects = projectDiscoveryService.DiscoverProjects(_path, true, includeFileBasedApps: true);

            // Assert
            Assert.Contains(_looseFileBasedApp, projects);
            Assert.DoesNotContain(_looseNonFileBasedApp, projects);
            Assert.DoesNotContain(_projectConeFileBasedApp, projects);
            Assert.Contains(_project4, projects);
        }

        [Theory]
        [InlineData("#!/usr/bin/env dotnet\n", true)]
        [InlineData("﻿#!/usr/bin/env dotnet\n", true)] // UTF-8 byte order mark before the shebang
        [InlineData("﻿#!", true)]
        [InlineData("#!", true)]
        [InlineData("#", false)]
        [InlineData("﻿#", false)]
        [InlineData("﻿", false)]
        [InlineData("", false)]
        [InlineData("// #!/usr/bin/env dotnet\n", false)]
        [InlineData("#:package Humanizer@2.14.1\n", false)]
        public void RecursiveIncludesFileBasedAppsOnlyWhenTheyStartWithAShebang(string content, bool included)
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project4, Singletons.NullObject},
                { _looseFileBasedApp, new MockFileData(System.Text.Encoding.UTF8.GetBytes(content))}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            var projects = projectDiscoveryService.DiscoverProjects(_path, true, includeFileBasedApps: true);

            // Assert
            Assert.Equal(included, projects.Contains(_looseFileBasedApp));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RecursiveIncludesCSharpAndFSharpProjects(bool includeFileBasedApps)
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project1, Singletons.NullObject},
                { _project3, Singletons.NullObject},
                { _nonProjectFile, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            var projects = projectDiscoveryService.DiscoverProjects(_path, true, includeFileBasedApps);

            // Assert
            Assert.Equal(new[] { _project1, _project3 }, projects.OrderBy(p => p, System.StringComparer.Ordinal));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RecursiveWithRelativePathReturnsAbsolutePaths(bool includeFileBasedApps)
        {
            // Arrange
            // MockFileSystem lists absolute paths even for a relative directory, so this needs the real file system.
            var relativePath = "dotnet-outdated-discovery-" + System.Guid.NewGuid().ToString("N");
            var absolutePath = Path.Combine(Directory.GetCurrentDirectory(), relativePath);
            var project = Path.Combine(absolutePath, "sub", "project.csproj");
            var fileBasedApp = Path.Combine(absolutePath, "scripts", "app.cs");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(project)!);
                Directory.CreateDirectory(Path.GetDirectoryName(fileBasedApp)!);
                File.WriteAllText(project, "<Project />");
                File.WriteAllText(fileBasedApp, "#!/usr/bin/env dotnet\n");
                var projectDiscoveryService = new ProjectDiscoveryService(new FileSystem());

                // Act
                var projects = projectDiscoveryService.DiscoverProjects(relativePath, true, includeFileBasedApps);

                // Assert
                Assert.Equal(includeFileBasedApps ? new[] { project, fileBasedApp } : new[] { project }, projects);
            }
            finally
            {
                if (Directory.Exists(absolutePath))
                    Directory.Delete(absolutePath, recursive: true);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RecursiveWithoutProjectsThrows(bool includeFileBasedApps)
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _nonProjectFile, Singletons.NullObject},
                { _looseNonFileBasedApp, new MockFileData("Console.WriteLine();")}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            var exception = Assert.Throws<CommandValidationException>(() => projectDiscoveryService.DiscoverProjects(_path, true, includeFileBasedApps));

            // Assert
            Assert.Equal(string.Format(CultureInfo.InvariantCulture, ValidationErrorMessages.DirectoryDoesNotContainSolutionsOrProjects, _path), exception.Message);
        }

        [Fact]
        public void NoSolutionsOrProjectsThrows()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>(), _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act

            // Assert
            var exception = Assert.Throws<CommandValidationException>(() => projectDiscoveryService.DiscoverProjects(_path));
            Assert.Equal(string.Format(CultureInfo.InvariantCulture, ValidationErrorMessages.DirectoryDoesNotContainSolutionsOrProjects, _path), exception.Message);
        }

        [Fact]
        public void SingleProjectReturnsCsProject()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project1, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            string project = projectDiscoveryService.DiscoverProjects(_path).Single();

            // Assert
            Assert.Equal(_project1, project);
        }

        [Fact]
        public void SingleProjectReturnsFsProject()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _project3, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            string project = projectDiscoveryService.DiscoverProjects(_path).Single();

            // Assert
            Assert.Equal(_project3, project);
        }

        [Fact]
        public void SingleSolutionFilterReturnsSolution()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _solutionFilter1, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            var projects = projectDiscoveryService.DiscoverProjects(_path);

            // Assert
            Assert.Single(projects);
            Assert.Equal(_solutionFilter1, projects[0]);
        }

        [Fact]
        public void SingleSolutionReturnsSolution()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _solution1, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            string project = projectDiscoveryService.DiscoverProjects(_path).Single();

            // Assert
            Assert.Equal(_solution1, project);
        }

        [Fact]
        public void SingleSolutionXReturnsSolution()
        {
            // Arrange
            var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
            {
                { _solutionX1, Singletons.NullObject}
            }, _path);
            var projectDiscoveryService = new ProjectDiscoveryService(fileSystem);

            // Act
            string project = projectDiscoveryService.DiscoverProjects(_path).Single();

            // Assert
            Assert.Equal(_solutionX1, project);
        }
    }
}
