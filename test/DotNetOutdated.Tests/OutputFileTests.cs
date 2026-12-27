using System;
using System.IO.Abstractions.TestingHelpers;
using System.Threading;
using System.Threading.Tasks;
using DotNetOutdated.Core.Models;
using DotNetOutdated.Core.Services;
using NSubstitute;
using Xunit;

namespace DotNetOutdated.Tests;

public class OutputFileTests
{
    [Theory]
    [InlineData(OutputFormat.Markdown, "# Outdated Packages")]
    [InlineData(OutputFormat.Json, "\"Projects\": []")]
    [InlineData(OutputFormat.Csv, "ProjectName")]
    public async Task WritesRequestedReportWhenNoUpdatesAreFound(OutputFormat format, string expected)
    {
        var files = new MockFileSystem();
        var outdated = Substitute.For<IOutdatedDependencyService>();
        outdated.FindOutdatedAsync(Arg.Any<string>(), Arg.Any<OutdatedOptions>(), Arg.Any<IProgress<OutdatedReportStage>>(), Arg.Any<CancellationToken>())
            .Returns(new OutdatedReport { Projects = [] });
        var program = new Program(
            files, Substitute.For<IReporter>(), outdated, Substitute.For<IReferenceUpgrader>(),
            Substitute.For<INuGetPackageInfoService>(), new DotNetRunnerOptions())
        {
            OutputFilename = "report",
            OutputFileFormat = format,
            FailOnUpdates = true,
        };

        Assert.Equal(0, await program.OnExecute(new RecordingConsole()));
        Assert.Contains(expected, files.File.ReadAllText("report"), StringComparison.Ordinal);
    }
}
