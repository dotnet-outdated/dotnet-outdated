#nullable enable annotations

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DotNetOutdated.Core.Models;
using DotNetOutdated.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NuGet.Versioning;
using Xunit;

namespace DotNetOutdated.Tests;

/// <summary>
/// Skips the test when the installed .NET SDK is older than the minimum required for file-based apps.
/// Inherits <see cref="FactAttribute"/> so xUnit discovers and runs the test method.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresFileBasedAppSdkAttribute : FactAttribute
{
    private static readonly Version MinimumSdkVersion = new(10, 0, 300);

    public RequiresFileBasedAppSdkAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!DotNetSdkDetector.HasSdkVersionAtLeast(MinimumSdkVersion))
        {
            Skip = $"Requires .NET SDK {MinimumSdkVersion} or newer.";
        }
    }
}

/// <summary>
/// Skips the test when the installed .NET SDK is older than the first one whose file-based apps support
/// <c>#:include</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresFileBasedAppIncludeSdkAttribute : FactAttribute
{
    private static readonly Version MinimumSdkVersion = new(11, 0, 100);

    public RequiresFileBasedAppIncludeSdkAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!DotNetSdkDetector.HasSdkVersionAtLeast(MinimumSdkVersion))
        {
            Skip = $"Requires .NET SDK {MinimumSdkVersion} or newer.";
        }
    }
}

/// <summary>
/// Skips the test when the process cannot create symbolic links (e.g. Windows without Developer Mode or elevation).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresSymbolicLinksAttribute : FactAttribute
{
    public RequiresSymbolicLinksAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        var target = Path.Combine(Path.GetTempPath(), "symlink-target-" + Guid.NewGuid().ToString("N"));
        var link = target + "-link";
        Directory.CreateDirectory(target);
        try
        {
            Directory.CreateSymbolicLink(link, target);
            Directory.Delete(link);
        }
        catch (IOException)
        {
            Skip = "Requires the privilege to create symbolic links.";
        }
        catch (UnauthorizedAccessException)
        {
            Skip = "Requires the privilege to create symbolic links.";
        }
        finally
        {
            Directory.Delete(target);
        }
    }
}

internal static class DotNetSdkDetector
{
    public static bool HasSdkVersionAtLeast(Version minimumVersion)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("dotnet", "--list-sdks")
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            });

            if (process is null)
            {
                return false;
            }

            var output = process.StandardOutput.ReadToEnd();

            if (!process.WaitForExit(milliseconds: 10_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(milliseconds: 5_000);
                return false;
            }

            if (process.ExitCode != 0)
            {
                return false;
            }

            return output
                .Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
                .Where(sdkVersion => !string.IsNullOrWhiteSpace(sdkVersion))
                .Select(sdkVersion => sdkVersion!.Split('-')[0])
                .Any(sdkVersion => Version.TryParse(sdkVersion, out var version) && version.CompareTo(minimumVersion) >= 0);
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}

public static class EndToEndTests
{
    [Theory]
    [InlineData("--version-lock:Major", "1.1.0")]
    [InlineData("--version-lock:Minor", "1.0.0")]
    [InlineData("--pre-release:Always", "3.0.0-preview.1")]
    public static void LocalToolsRespectVersionOptions(string option, string expected)
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "NuGet.Config"), TestPackageFeed.NuGetConfig);
        File.WriteAllText(Path.Combine(directory.Path, "dotnet-tools.json"),
            """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""");
        var output = Path.Combine(directory.Path, "report.json");

        var expectedExitCode = expected == "1.0.0" ? 0 : 2;
        Assert.Equal(expectedExitCode, Program.Main([directory.Path, option, "--include-up-to-date", "--fail-on-updates", "--output", output]));
        using var report = JsonDocument.Parse(File.ReadAllText(output));
        var dependency = report.RootElement.GetProperty("Projects")[0].GetProperty("TargetFrameworks")[0].GetProperty("Dependencies")[0];
        Assert.Equal("1.0.0", dependency.GetProperty("ResolvedVersion").GetString());
        Assert.Equal(expected, dependency.GetProperty("LatestVersion").GetString());
    }

    [Fact]
    public static void LocalToolUpgradeSkipsManifestChangesAndRespectsFilters()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "NuGet.Config"), TestPackageFeed.NuGetConfig);
        Directory.CreateDirectory(Path.Combine(directory.Path, ".config"));
        var path = Path.Combine(directory.Path, ".config", "dotnet-tools.json");
        const string original = "{\r\n  \"version\": 1,\r\n  \"isRoot\": true,\r\n  \"tools\": {\r\n    \"DotNetOutdated.Fake.Tool\": { \"version\": \"1.0.0\", \"commands\": [\"tool\"] },\r\n    \"DotNetOutdated.Fake.Json\": { \"version\": \"11.0.1\", \"commands\": [\"other\"] }\r\n  }\r\n}\r\n";
        File.WriteAllText(path, original);

        var (exitCode, output) = RunAndCaptureOutput(["--upgrade", "--include", "fake", "--exclude", "json", directory.Path]);
        Assert.Equal(0, exitCode);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Contains("dotnet tool update --local DotNetOutdated.Fake.Tool --version 2.0.0", output);
        Assert.DoesNotContain("DotNetOutdated.Fake.Json", output);
    }

    [Fact]
    public static void LocalToolDiscoveryStopsAtRootAndWorksFromChildDirectory()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "NuGet.Config"), TestPackageFeed.NuGetConfig);
        var child = Path.Combine(directory.Path, "child");
        var nested = Path.Combine(child, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(directory.Path, "dotnet-tools.json"),
            """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Json":{"version":"11.0.1","commands":["other"]}}}""");
        var childManifest = Path.Combine(child, "dotnet-tools.json");
        File.WriteAllText(childManifest,
            """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""");
        var output = Path.Combine(nested, "report.json");

        Assert.Equal(0, Program.Main([nested, "--output", output]));
        using var report = JsonDocument.Parse(File.ReadAllText(output));
        var project = Assert.Single(report.RootElement.GetProperty("Projects").EnumerateArray());
        Assert.Equal(childManifest, project.GetProperty("FilePath").GetString());
    }

    [Fact]
    public static void LocalToolDiscoveryFindsBothManifestLocationsInParentDirectories()
    {
        using var directory = new TemporaryDirectory();
        var child = Path.Combine(directory.Path, "child");
        Directory.CreateDirectory(Path.Combine(child, ".config"));
        var rootManifest = Path.Combine(directory.Path, "dotnet-tools.json");
        var childManifest = Path.Combine(child, ".config", "dotnet-tools.json");
        File.WriteAllText(rootManifest, """{"version":1,"isRoot":true,"tools":{}}""");
        File.WriteAllText(childManifest, """{"version":1,"isRoot":false,"tools":{}}""");
        var project = Path.Combine(child, "test.csproj");
        File.WriteAllText(project, "<Project />");
        var service = new LocalToolManifestService(new System.IO.Abstractions.FileSystem(), null!);

        Assert.Equal(new[] { childManifest, rootManifest }, service.Discover(project));
    }

    [Fact]
    public static void CurrentLocalToolsDoNotFailBuildByDefault()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "NuGet.Config"), TestPackageFeed.NuGetConfig);
        File.WriteAllText(Path.Combine(directory.Path, "dotnet-tools.json"),
            """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"2.0.0","commands":["tool"]}}}""");

        Assert.Equal(0, Program.Main([directory.Path, "--include-up-to-date", "--fail-on-updates"]));
    }

    [Fact]
    public static void LocalToolsAndProjectPackagesAreReportedButOnlyPackagesAreUpgraded()
    {
        using var project = TestSetup("development-dependencies");
        var path = Path.Combine(project.Path, "dotnet-tools.json");
        File.WriteAllText(path,
            """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""");
        var output = Path.Combine(project.Path, "report.json");

        Assert.Equal(2, Program.Main([project.Path, "--upgrade", "--fail-on-updates", "--output", output]));
        using var report = JsonDocument.Parse(File.ReadAllText(output));
        Assert.Contains(report.RootElement.GetProperty("Projects").EnumerateArray(),
            item => item.GetProperty("FilePath").GetString() == path &&
                    item.GetProperty("TargetFrameworks")[0].GetProperty("Dependencies")[0].GetProperty("LatestVersion").GetString() == "2.0.0");
        Assert.Contains(report.RootElement.GetProperty("Projects").EnumerateArray(),
            item => item.GetProperty("FilePath").GetString() != path);
        Assert.Contains("\"version\":\"1.0.0\"", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("--no-tools")]
    [InlineData("-nt")]
    public static void LocalToolsAreNotReportedOrUpgradedWhenOptedOut(string option)
    {
        using var project = TestSetup("development-dependencies");
        var path = Path.Combine(project.Path, "dotnet-tools.json");
        const string manifest = """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""";
        File.WriteAllText(path, manifest);
        var output = Path.Combine(project.Path, "report.json");

        Assert.Equal(0, Program.Main([option, project.Path, "--upgrade", "--output", output]));
        Assert.DoesNotContain("DotNetOutdated.Fake.Tool", File.ReadAllText(output));
        Assert.Equal(manifest, File.ReadAllText(path));
    }

    [Fact]
    public static void LocalToolUpgradeLeavesUtf8BomManifestUnchanged()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "NuGet.Config"), TestPackageFeed.NuGetConfig);
        var path = Path.Combine(directory.Path, "dotnet-tools.json");
        const string content = """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""";
        File.WriteAllText(path, content, new System.Text.UTF8Encoding(true));

        Assert.Equal(0, Program.Main([directory.Path, "--upgrade"]));
        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble));
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public static void LocalToolUpgradeSkipsManifestChangesAndPrintsPinnedCommand()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "dotnet-tools.json");
        File.WriteAllText(path,
            """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""");
        var project = new OutdatedProject
        {
            Name = "tools",
            FilePath = path,
            TargetFrameworks = [new OutdatedTargetFramework
            {
                Name = NuGet.Frameworks.NuGetFramework.AnyFramework,
                Dependencies = [new OutdatedDependency
                {
                    Dependency = new Dependency { Name = "DotNetOutdated.Fake.Tool", VersionRange = VersionRange.Parse("1.0.0"), ResolvedVersion = NuGetVersion.Parse("1.0.0") },
                    LatestVersion = NuGetVersion.Parse("2.0.0"),
                }],
            }],
        };
        var service = new LocalToolManifestService(new System.IO.Abstractions.FileSystem(), null!);
        using var console = new MockConsole();

        Assert.True(service.Upgrade([project], console));
        using var manifest = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("1.0.0", manifest.RootElement.GetProperty("tools").GetProperty("DotNetOutdated.Fake.Tool").GetProperty("version").GetString());
        Assert.Contains("dotnet tool update --local DotNetOutdated.Fake.Tool --version 2.0.0", console.WrittenOut);
    }

    [Fact]
    public static void LocalToolUpgradeSkipsManifestChangesAndPrintsPinnedCommands()
    {
        using var directory = new TemporaryDirectory();
        const string content = """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""";
        var first = Path.Combine(directory.Path, "first.json");
        var second = Path.Combine(directory.Path, "second.json");
        File.WriteAllText(first, content);
        File.WriteAllText(second, content);
        OutdatedProject CreateProject(string path) => new()
        {
            Name = "tools",
            FilePath = path,
            TargetFrameworks = [new OutdatedTargetFramework
            {
                Name = NuGet.Frameworks.NuGetFramework.AnyFramework,
                Dependencies = [new OutdatedDependency
                {
                    Dependency = new Dependency { Name = "DotNetOutdated.Fake.Tool", VersionRange = VersionRange.Parse("1.0.0"), ResolvedVersion = NuGetVersion.Parse("1.0.0") },
                    LatestVersion = NuGetVersion.Parse("2.0.0"),
                }],
            }],
        };
        var service = new LocalToolManifestService(new System.IO.Abstractions.FileSystem(), null!);
        using var console = new MockConsole();

        Assert.True(service.Upgrade([CreateProject(first), CreateProject(second)], console));

        Assert.Contains("\"version\":\"1.0.0\"", File.ReadAllText(first));
        Assert.Contains("\"version\":\"1.0.0\"", File.ReadAllText(second));
        Assert.Contains("dotnet tool update --local DotNetOutdated.Fake.Tool --version 2.0.0", console.WrittenOut);
        Assert.Contains($"--tool-manifest \"{first}\"", console.WrittenOut);
        Assert.Contains($"--tool-manifest \"{second}\"", console.WrittenOut);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void LocalToolUpgradeGuidanceAccountsForManifestSettingsDirectory(bool configDirectory)
    {
        using var directory = new TemporaryDirectory();
        var manifestDirectory = configDirectory ? Path.Combine(directory.Path, ".config") : directory.Path;
        var path = Path.Combine(manifestDirectory, "dotnet-tools.json");
        var project = new OutdatedProject
        {
            Name = "tools",
            FilePath = path,
            TargetFrameworks = [new OutdatedTargetFramework
            {
                Name = NuGet.Frameworks.NuGetFramework.AnyFramework,
                Dependencies = [new OutdatedDependency
                {
                    Dependency = new Dependency { Name = "Fake.Tool", VersionRange = VersionRange.Parse("1.0.0"), ResolvedVersion = NuGetVersion.Parse("1.0.0") },
                    LatestVersion = NuGetVersion.Parse("2.0.0"),
                }],
            }],
        };
        var service = new LocalToolManifestService(new System.IO.Abstractions.FileSystem(), null!);
        using var console = new MockConsole();

        Assert.True(service.Upgrade([project], console));
        Assert.Contains($"dotnet tool update --local Fake.Tool --version 2.0.0 --tool-manifest \"{path}\"", console.WrittenOut);
        if (configDirectory)
            Assert.DoesNotContain("SDK 10", console.WrittenOut);
        else
            Assert.Contains("SDK 10 or later", console.WrittenOut);
    }

    [Fact]
    public static void InvalidLocalToolManifestIsSkippedWithWarning()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "dotnet-tools.json"),
            """{"version":1,"isRoot":true,"tools":{"broken":{"version":"invalid","commands":["broken"]}}}""");
        var warnings = new List<string>();

        var manifests = new LocalToolManifestService(new System.IO.Abstractions.FileSystem(), null!).Discover(directory.Path, warnings.Add);

        Assert.DoesNotContain(Path.Combine(directory.Path, "dotnet-tools.json"), manifests);
        Assert.Contains(warnings, warning => warning.Contains("dotnet-tools.json"));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("markdown")]
    public static void LocalToolsAppearInOtherReportFormats(string format)
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "NuGet.Config"), TestPackageFeed.NuGetConfig);
        File.WriteAllText(Path.Combine(directory.Path, "dotnet-tools.json"),
            """{"version":1,"isRoot":true,"tools":{"DotNetOutdated.Fake.Tool":{"version":"1.0.0","commands":["tool"]}}}""");
        var output = Path.Combine(directory.Path, "report.txt");

        Assert.Equal(0, Program.Main([directory.Path, "--output-format", format, "--output", output]));
        var text = File.ReadAllText(output);
        Assert.Contains("DotNetOutdated.Fake.Tool", text);
        Assert.Contains("1.0.0", text);
        Assert.Contains("2.0.0", text);
    }

    [Theory]
    [InlineData("build-props")]
    [InlineData("development-dependencies")]
    [InlineData("direct-reference-variables")]
    [InlineData("multi-target", Skip = "Fails on Windows in GitHub Actions for some reason.")]
    public static void Can_Upgrade_Project(string testProjectName)
    {
        using var project = TestSetup(testProjectName);

        var actual = Program.Main([project.Path]);
        Assert.Equal(0, actual);
    }

    [Theory]
    [InlineData("development-dependencies-lock", "", 0)]
    [InlineData("development-dependencies-lock", "linux-x64", 0)]
    [InlineData("development-dependencies-lock", "windows-x64", 1)]
    public static void Can_Upgrade_Lock_Project(string testProjectName, string runtime, int expectedExitCode)
    {
        using var project = TestSetup(testProjectName);

        var list = new List<string> { project.Path };

        if (!string.IsNullOrEmpty(runtime))
        {
            list.Add($"--runtime {runtime}");
        }

        var actual = Program.Main([.. list]);
        Assert.Equal(expectedExitCode, actual);
    }

    [Theory]
    [InlineData(OutputFormat.Json)]
    [InlineData(OutputFormat.Csv)]
    [InlineData(OutputFormat.Markdown)]
    public static void All_Formatters_Succeed(OutputFormat format)
    {
        using var project = TestSetup("development-dependencies");

        var outputExtension = format switch
        {
            OutputFormat.Json => "json",
            OutputFormat.Csv => "csv",
            OutputFormat.Markdown => "md",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        var outputPath = Path.Combine(project.Path, Path.ChangeExtension("output", outputExtension));

        var actual = Program.Main([project.Path, "--output", outputPath, "--output-format", format.ToString()]);
        Assert.Equal(0, actual);
    }

    [RequiresFileBasedAppSdk]
    public static void Can_Analyze_File_Based_App()
    {
        using var project = TestSetup("file-based-app");

        var appPath = Path.Combine(project.Path, "app.cs");
        var outputPath = Path.Combine(project.Path, "output.json");

        var actual = Program.Main([appPath, "--output", outputPath, "--output-format:json"]);
        Assert.Equal(0, actual);

        using var output = JsonDocument.Parse(File.ReadAllText(outputPath));
        var analyzedProject = Assert.Single(output.RootElement.GetProperty("Projects").EnumerateArray());

        Assert.Equal("app.cs", analyzedProject.GetProperty("Name").GetString());
        Assert.Equal(Path.GetFullPath(appPath), analyzedProject.GetProperty("FilePath").GetString());

        var analyzedDependency = Assert.Single(
            analyzedProject
                .GetProperty("TargetFrameworks")
                .EnumerateArray()
                .SelectMany(targetFramework => targetFramework.GetProperty("Dependencies").EnumerateArray()),
            dependency => dependency.GetProperty("Name").GetString() == "DotNetOutdated.Fake.Json");

        Assert.Equal("11.0.1", analyzedDependency.GetProperty("ResolvedVersion").GetString());
        Assert.Equal("13.0.4", analyzedDependency.GetProperty("LatestVersion").GetString());
    }

    [RequiresFileBasedAppSdk]
    public static void Can_Upgrade_File_Based_App_With_Variables_Preserves_Variable_References()
    {
        using var project = TestSetup("file-based-app");

        var appPath = Path.Combine(project.Path, "app.cs");

        var actual = Program.Main([appPath, "--upgrade", "--no-restore"]);
        Assert.Equal(0, actual);

        var content = File.ReadAllText(appPath);

        Assert.Contains("#:property FakeJsonPackageId=DotNetOutdated.Fake.Json", content);
        Assert.Contains("#:property FakeJsonPackageVersion=13.0.4", content);
        Assert.Contains("#:package $(FakeJsonPackageId)@$(FakeJsonPackageVersion)", content);
    }

    [RequiresFileBasedAppSdk]
    public static void Can_Upgrade_File_Based_App_With_Direct_Package_Directive()
    {
        using var project = TestSetup("file-based-app-direct-package");

        var appPath = Path.Combine(project.Path, "app.cs");

        var actual = Program.Main([appPath, "--upgrade", "--no-restore"]);
        Assert.Equal(0, actual);

        var content = File.ReadAllText(appPath);

        Assert.Contains("#:package DotNetOutdated.Fake.Json@13.0.4", content);
    }

    // The package is declared in a file app.cs includes, so it is upgraded there and app.cs is left alone (#843).
    [RequiresFileBasedAppIncludeSdk]
    public static void Can_Analyze_And_Upgrade_File_Based_App_With_Package_In_Included_File()
    {
        using var project = TestSetup("file-based-app-include");

        var appPath = Path.Combine(project.Path, "app.cs");
        var includedPath = Path.Combine(project.Path, "lib", "json.cs");
        var outputPath = Path.Combine(project.Path, "output.json");
        var originalApp = File.ReadAllText(appPath);

        Assert.Equal(0, Program.Main([appPath, "--output", outputPath, "--output-format:json"]));

        using (var output = JsonDocument.Parse(File.ReadAllText(outputPath)))
        {
            var analyzedProject = Assert.Single(output.RootElement.GetProperty("Projects").EnumerateArray());
            var analyzedDependency = Assert.Single(
                analyzedProject
                    .GetProperty("TargetFrameworks")
                    .EnumerateArray()
                    .SelectMany(targetFramework => targetFramework.GetProperty("Dependencies").EnumerateArray()),
                dependency => dependency.GetProperty("Name").GetString() == "DotNetOutdated.Fake.Json");

            Assert.Equal("11.0.1", analyzedDependency.GetProperty("ResolvedVersion").GetString());
            Assert.Equal("13.0.4", analyzedDependency.GetProperty("LatestVersion").GetString());
        }

        Assert.Equal(0, Program.Main([appPath, "--upgrade"]));

        Assert.Equal(originalApp, File.ReadAllText(appPath));
        // Git may check the project out with CRLF line endings, so compare the line.
        Assert.Equal("#:package DotNetOutdated.Fake.Json@13.0.4", File.ReadLines(includedPath).First());
    }

    [RequiresFileBasedAppSdk]
    public static void Can_Analyze_File_Based_App_With_Sdk_Directive()
    {
        using var project = TestSetup("file-based-app-sdk");

        var appPath = Path.Combine(project.Path, "app.cs");
        var outputPath = Path.Combine(project.Path, "output.json");

        var actual = Program.Main([appPath, "--output", outputPath, "--output-format:json"]);
        Assert.Equal(0, actual);

        using var output = JsonDocument.Parse(File.ReadAllText(outputPath));
        var analyzedProject = Assert.Single(output.RootElement.GetProperty("Projects").EnumerateArray());

        Assert.Equal("app.cs", analyzedProject.GetProperty("Name").GetString());
        Assert.Equal(Path.GetFullPath(appPath), analyzedProject.GetProperty("FilePath").GetString());

        var dependencies = analyzedProject
            .GetProperty("TargetFrameworks")
            .EnumerateArray()
            .SelectMany(targetFramework => targetFramework.GetProperty("Dependencies").EnumerateArray())
            .ToList();

        Assert.Contains(dependencies, dependency => dependency.GetProperty("Name").GetString() == "DotNetOutdated.Fake.App.Sdk");
        Assert.DoesNotContain(dependencies, dependency => dependency.GetProperty("Name").GetString() == "DotNetOutdated.Fake.App.Generator");

        var analyzedSdk = Assert.Single(dependencies, dependency => dependency.GetProperty("Name").GetString() == "DotNetOutdated.Fake.App.Sdk");

        Assert.Equal("6.0.0", analyzedSdk.GetProperty("ResolvedVersion").GetString());
        Assert.Equal("6.1.0", analyzedSdk.GetProperty("LatestVersion").GetString());
    }

    [RequiresFileBasedAppSdk]
    public static void Can_Upgrade_File_Based_App_With_Sdk_Directive()
    {
        using var project = TestSetup("file-based-app-sdk");

        var appPath = Path.Combine(project.Path, "app.cs");

        var actual = Program.Main([appPath, "--upgrade", "--no-restore"]);
        Assert.Equal(0, actual);

        var content = File.ReadAllText(appPath);

        Assert.Contains("#:sdk DotNetOutdated.Fake.App.Sdk@6.1.0", content);
        Assert.DoesNotContain("DotNetOutdated.Fake.App.Generator", content);
    }

    // MCP clients written before update_package took a "kind" don't send one (#827).
    [RequiresFileBasedAppSdk]
    public static void Mcp_Update_Without_Kind_Updates_File_Based_App_Sdk_Directive()
    {
        using var project = TestSetup("file-based-app-sdk");

        var appPath = Path.Combine(project.Path, "app.cs");

        var result = CallMcpUpdatePackage(appPath, "DotNetOutdated.Fake.App.Sdk", "6.1.0", "net10.0");

        Assert.False(result.TryGetProperty("isError", out _), result.ToString());
        var content = File.ReadAllText(appPath);
        Assert.Contains("#:sdk DotNetOutdated.Fake.App.Sdk@6.1.0", content);
        Assert.DoesNotContain("#:package", content);
    }

    [Fact]
    public static void Mcp_Update_Without_Kind_Updates_Versioned_Project_Sdk()
    {
        using var project = TestSetup("project-sdk-attribute");

        var projectFilePath = Path.Combine(project.Path, "project-sdk-attribute.csproj");

        var result = CallMcpUpdatePackage(projectFilePath, "DotNetOutdated.Fake.NoTargets.Sdk", "3.8.0", "netstandard2.0");

        Assert.False(result.TryGetProperty("isError", out _), result.ToString());
        var content = File.ReadAllText(projectFilePath);
        Assert.Contains("<Project Sdk=\"DotNetOutdated.Fake.NoTargets.Sdk/3.8.0\">", content);
        Assert.DoesNotContain("PackageReference", content);
    }

    [RequiresFileBasedAppSdk]
    public static void File_Based_App_With_Outdated_Package_Fails_On_Updates()
    {
        using var project = TestSetup("file-based-app");

        var actual = Program.Main([Path.Combine(project.Path, "app.cs"), "--fail-on-updates"]);

        Assert.Equal(2, actual);
    }

    [RequiresFileBasedAppSdk]
    public static void File_Based_App_With_Outdated_Sdk_Fails_On_Updates()
    {
        using var project = TestSetup("file-based-app-sdk");

        var actual = Program.Main([Path.Combine(project.Path, "app.cs"), "--fail-on-updates"]);

        Assert.Equal(2, actual);
    }

    [Theory]
    [InlineData("sdk-injected-packages", false)]
    [InlineData("sdk-injected-packages", true)]
    [InlineData("sdk-injected-packages-restore-path", false)]
    public static void Packages_Injected_By_Custom_Sdk_Are_Auto_Referenced(string testProjectName, bool includeAutoReferences)
    {
        using var project = TestSetup(testProjectName);

        var outputPath = Path.Combine(project.Path, "output.json");

        List<string> arguments = [project.Path, "--output", outputPath, "--output-format:json"];
        if (includeAutoReferences)
        {
            arguments.Add("--include-auto-references");
        }

        var actual = Program.Main([.. arguments]);
        Assert.Equal(0, actual);

        using var output = JsonDocument.Parse(File.ReadAllText(outputPath));
        var dependencyNames = output.RootElement
            .GetProperty("Projects").EnumerateArray()
            .SelectMany(p => p.GetProperty("TargetFrameworks").EnumerateArray())
            .SelectMany(tfm => tfm.GetProperty("Dependencies").EnumerateArray())
            .Select(d => d.GetProperty("Name").GetString())
            .ToList();

        Assert.Contains("DotNetOutdated.Fake.Json", dependencyNames);
        Assert.Equal(includeAutoReferences, dependencyNames.Contains("DotNetOutdated.Fake.TestFramework"));
        Assert.Equal(includeAutoReferences, dependencyNames.Contains("DotNetOutdated.Fake.TestHost"));
    }

    [Fact]
    public static void Can_Upgrade_Project_With_Packages_Injected_By_Custom_Sdk()
    {
        using var project = TestSetup("sdk-injected-packages");

        var actual = Program.Main([project.Path, "--upgrade"]);
        Assert.Equal(0, actual);

        var content = File.ReadAllText(Path.Combine(project.Path, "sdk-injected-packages.csproj"));

        Assert.Contains("<PackageReference Include=\"DotNetOutdated.Fake.Json\" Version=\"13.0.4\" />", content);
        Assert.DoesNotContain("DotNetOutdated.Fake.TestFramework", content);
        Assert.DoesNotContain("DotNetOutdated.Fake.TestHost", content);
    }

    [Theory]
    [InlineData("project-sdk-attribute", "<Project Sdk=\"DotNetOutdated.Fake.NoTargets.Sdk/3.7.0\">")]
    [InlineData("project-sdk-element", "<Sdk Name=\"DotNetOutdated.Fake.NoTargets.Sdk\" Version=\"3.7.0\" />")]
    [InlineData("project-sdk-import", "Sdk=\"DotNetOutdated.Fake.NoTargets.Sdk\" Version=\"3.7.0\"")]
    public static void Can_Upgrade_Project_With_Versioned_Project_Sdk(string testProjectName, string originalSdkDeclaration)
    {
        using var project = TestSetup(testProjectName);

        var actual = Program.Main([project.Path, "--upgrade"]);
        Assert.Equal(0, actual);

        var projectFilePath = Path.Combine(project.Path, $"{testProjectName}.csproj");
        var content = File.ReadAllText(projectFilePath);

        Assert.DoesNotContain(originalSdkDeclaration, content);
        Assert.DoesNotContain("PackageReference", content);

        var sdk = Assert.Single(ProjectSdkReferenceHelper.Discover(new System.IO.Abstractions.FileSystem(), projectFilePath));
        Assert.Equal("DotNetOutdated.Fake.NoTargets.Sdk", sdk.Name);
        Assert.Equal(new NuGetVersion("3.8.0"), sdk.ResolvedVersion);
    }

    [Theory]
    [InlineData("empty-solution", null, "Empty.sln")]
    [InlineData("empty-solution", "Empty.sln", "Empty.sln")]
    [InlineData("empty-slnx", "Empty.slnx", "Empty.slnx")]
    [InlineData("empty-solution-filter", "Empty.slnf", "Empty.slnf")]
    public static void Reports_Friendly_Message_For_Solution_With_No_Projects(string testProjectName, string? inputFile, string reportedFile)
    {
        using var project = TestSetup(testProjectName);
        var input = inputFile is null ? project.Path : Path.Combine(project.Path, inputFile);

        var (exitCode, output) = RunAndCaptureOutput(input);

        Assert.Equal(1, exitCode);
        var expected = string.Format(
            CultureInfo.InvariantCulture,
            DotNetOutdated.Core.Resources.ValidationErrorMessages.NoRestorableProjectsInSolution,
            Path.Combine(project.Path, reportedFile));
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", output, StringComparison.Ordinal);
    }

    [Fact]
    public static void Can_Upgrade_Project_With_Maximum_Version()
    {
        using var directory = TestSetup("max-version");

        var outputPath = Path.Combine(directory.Path, "output.json");

        var actual = Program.Main([directory.Path, "--upgrade", "--maximum-version:8.0", "--output", outputPath, "--output-format:json"]);
        Assert.Equal(0, actual);

        var output = JsonNode.Parse(File.ReadAllText(outputPath));

        foreach (var project in output["Projects"].AsArray())
        {
            foreach (var tfm in project["TargetFrameworks"].AsArray())
            {
                foreach (var dependency in tfm["Dependencies"].AsArray())
                {
                    Assert.Equal("8.0.1", (string)dependency["LatestVersion"]);
                }
            }
        }

        var csproj = XDocument.Load(Path.Combine(directory.Path, "Project.csproj"));
        var csprojDependencyVersions = csproj.Descendants("PackageReference")
            .ToDictionary(e => (string)e.Attribute("Include"), e => (string)e.Attribute("Version"));

        Assert.Equal("8.0.1", csprojDependencyVersions["DotNetOutdated.Fake.TextJson"]);
    }

    [Fact]
    public static void Maximum_Version_Never_Widens_Declared_Version_Ranges()
    {
        using var directory = TestSetup("max-version-ranges");

        var outputPath = Path.Combine(directory.Path, "output.json");

        var actual = Program.Main([directory.Path, "--maximum-version:8.0", "--output", outputPath, "--output-format:json"]);
        Assert.Equal(0, actual);

        using var output = JsonDocument.Parse(File.ReadAllText(outputPath));

        var latestVersions = new Dictionary<string, NuGetVersion>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in output.RootElement.GetProperty("Projects").EnumerateArray())
        {
            foreach (var tfm in project.GetProperty("TargetFrameworks").EnumerateArray())
            {
                foreach (var dependency in tfm.GetProperty("Dependencies").EnumerateArray())
                {
                    latestVersions[dependency.GetProperty("Name").GetString()] =
                        NuGetVersion.Parse(dependency.GetProperty("LatestVersion").GetString());
                }
            }
        }

        // Exact pins are never upgraded, whether they are below or above the maximum version
        Assert.DoesNotContain("DotNetOutdated.Fake.TextEncodings", latestVersions.Keys);
        Assert.DoesNotContain("DotNetOutdated.Fake.AsyncInterfaces", latestVersions.Keys);

        // A declared upper bound below the maximum version wins: [6.0.0, 7.0.0)
        Assert.Equal(new NuGetVersion("6.0.1"), latestVersions["DotNetOutdated.Fake.Options"]);

        // The maximum version wins over a higher declared upper bound: [6.0.0, 10.0.0)
        Assert.Equal(new NuGetVersion("8.0.1"), latestVersions["DotNetOutdated.Fake.Logging"]);

        // An open-ended version is capped at the maximum version: 6.0.0
        Assert.Equal(new NuGetVersion("8.0.1"), latestVersions["DotNetOutdated.Fake.TextJson"]);
    }

    [Fact]
    public static void Can_Upgrade_With_Maximum_Version_Preserving_Declared_Ranges()
    {
        using var directory = TestSetup("max-version-ranges");

        var actual = Program.Main([directory.Path, "--upgrade", "--maximum-version:8.0"]);
        Assert.Equal(0, actual);

        var csproj = XDocument.Load(Path.Combine(directory.Path, "Project.csproj"));
        var versions = csproj.Descendants("PackageReference")
            .ToDictionary(e => (string)e.Attribute("Include"), e => (string)e.Attribute("Version"));

        // Exact pins are left alone
        Assert.Equal("[6.0.0]", versions["DotNetOutdated.Fake.TextEncodings"]);
        Assert.Equal("[9.0.0]", versions["DotNetOutdated.Fake.AsyncInterfaces"]);

        // Declared upper bounds are kept; --maximum-version only narrows the choice
        Assert.Equal("[6.0.1, 7.0.0)", versions["DotNetOutdated.Fake.Options"]);

        Assert.Equal("[8.0.1, 10.0.0)", versions["DotNetOutdated.Fake.Logging"]);

        // A plain version stays a plain version
        Assert.Equal("8.0.1", versions["DotNetOutdated.Fake.TextJson"]);
    }

    [Fact]
    public static void Can_Upgrade_Direct_Reference_With_Variables_Preserves_Variable_References()
    {
        using var project = TestSetup("direct-reference-variables");

        var actual = Program.Main([project.Path, "--upgrade"]);
        Assert.Equal(0, actual);

        var projectFilePath = Directory.GetFiles(project.Path, "*.csproj").First();
        var content = File.ReadAllText(projectFilePath);

        Assert.Contains("Version=\"$(FakeJsonVersion)\"", content);
        Assert.Contains("Version=\"$(FakeExtensionsVersion)\"", content);

        Assert.Contains("<FakeJsonVersion>13.0.4</FakeJsonVersion>", content);
        Assert.Contains("<FakeExtensionsVersion>10.0.0</FakeExtensionsVersion>", content);
    }

    [Fact]
    public static void Can_Upgrade_CPM_Preserves_Props_Whitespace()
    {
        using var project = TestSetup("central-package-management");
        var propsPath = Path.Combine(project.Path, "Directory.Packages.props");
        var original = "<Project>\n\n" +
            "\t<PropertyGroup>\n" +
            "\t\t<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n" +
            "\t</PropertyGroup>\n\n" +
            "\t<ItemGroup>\n" +
            "\t\t<PackageVersion Include=\"DotNetOutdated.Fake.Json\" Version=\"13.0.1\" />\n" +
            "\t</ItemGroup>\n\n" +
            "</Project>\n\n";
        File.WriteAllText(propsPath, original);

        var actual = Program.Main([project.Path, "--upgrade", "--maximum-version", "13.0.3"]);

        Assert.Equal(0, actual);
        Assert.Equal(original.Replace("13.0.1", "13.0.3"), File.ReadAllText(propsPath));
    }

    [Fact]
    public static void Can_Upgrade_CPVM_With_Variables_Preserves_Variable_References()
    {
        using var project = TestSetup("cpvm-variables");

        var actual = Program.Main([project.Path, "--upgrade"]);
        Assert.Equal(0, actual);

        var propsFilePath = Path.Combine(project.Path, "Directory.Packages.props");
        var content = File.ReadAllText(propsFilePath);

        // Verify variable references are preserved in Directory.Packages.props
        Assert.Contains("Version=\"$(FakeJsonVersion)\"", content);
        Assert.Contains("Version=\"$(FakeExtensionsVersion)\"", content);

        // The variables hold the new versions
        Assert.Contains("<FakeJsonVersion>13.0.4</FakeJsonVersion>", content);
        Assert.Contains("<FakeExtensionsVersion>10.0.0</FakeExtensionsVersion>", content);
    }

    [Fact]
    public static void Can_Upgrade_Cross_File_Variables_Preserves_Variable_References()
    {
        using var project = TestSetup("cross-file-variables");

        var actual = Program.Main([project.Path, "--upgrade"]);
        Assert.Equal(0, actual);

        // Variables are defined in Directory.Build.props
        var propsFilePath = Path.Combine(project.Path, "Directory.Build.props");
        var propsContent = File.ReadAllText(propsFilePath);

        // But used in the project file
        var projectFilePath = Directory.GetFiles(project.Path, "*.csproj").First();
        var projectContent = File.ReadAllText(projectFilePath);

        // Verify variable references are preserved in project file
        Assert.Contains("Version=\"$(FakeJsonVersion)\"", projectContent);
        Assert.Contains("Version=\"$(FakeExtensionsVersion)\"", projectContent);

        // The variables in Directory.Build.props hold the new versions
        Assert.Contains("<FakeJsonVersion>13.0.4</FakeJsonVersion>", propsContent);
        Assert.Contains("<FakeExtensionsVersion>10.0.0</FakeExtensionsVersion>", propsContent);
    }

    [Fact]
    public static void Can_Upgrade_Project_With_Version_Ranges()
    {
        using var directory = TestSetup("version-range");

        var outputPath = Path.Combine(directory.Path, "output.json");

        var actual = Program.Main([directory.Path, "--upgrade", "--output", outputPath, "--output-format:json"]);
        Assert.Equal(0, actual);

        var output = JsonNode.Parse(File.ReadAllText(outputPath));

        var jsonDependencyVersions = output["Projects"][0]["TargetFrameworks"][0]["Dependencies"].AsArray()
            .ToDictionary(d => (string)d["Name"], d => (string)d["LatestVersion"]);

        Assert.Equal("7.0.0", jsonDependencyVersions["DotNetOutdated.Fake.TextJson"]);
        Assert.Equal("7.0.0", jsonDependencyVersions["DotNetOutdated.Fake.DependencyInjection"]);

        var csproj = XDocument.Load(Path.Combine(directory.Path, "version-range.csproj"));
        var csprojDependencyVersions = csproj.Descendants("PackageReference")
            .ToDictionary(e => (string)e.Attribute("Include"), e => (string)e.Attribute("Version"));

        Assert.Equal("[7.0.0, 8.0.0)", csprojDependencyVersions["DotNetOutdated.Fake.TextJson"]);
        Assert.Equal("[7.0.0]", csprojDependencyVersions["DotNetOutdated.Fake.DependencyInjection"]);
    }

    [Fact]
    public static void Recursive_Reports_Each_Project_Once_When_A_Project_References_Another()
    {
        // B references A, so the restore graph of B holds A as well as B (issue #830).
        using var directory = TestSetup("recursive-solution");
        var outputPath = Path.Combine(directory.Path, "output.json");

        var actual = Program.Main([directory.Path, "--recursive", "--output", outputPath, "--output-format:json"]);
        Assert.Equal(0, actual);

        using var output = JsonDocument.Parse(File.ReadAllText(outputPath));
        var reportedPaths = output.RootElement.GetProperty("Projects").EnumerateArray()
            .Select(project => project.GetProperty("FilePath").GetString())
            .Order(StringComparer.Ordinal)
            .ToList();

        // Compare file names: which of the equivalent paths is reported (e.g. /var or /private/var on macOS) is not fixed.
        Assert.Equal(["A.csproj", "B.csproj"], reportedPaths.Select(Path.GetFileName));
    }

    [RequiresSymbolicLinks]
    public static void Recursive_Reports_Each_Project_Once_When_Reached_Through_A_Symbolic_Link()
    {
        // The project is analyzed through the link, but MSBuild reports a referenced project by its real path (issue #830).
        // The link's target is itself under a link, as on macOS where /var/folders/... is under /private/var.
        using var directory = TestSetup("recursive-solution");
        var parentLinkPath = directory.Path + "-parent";
        Directory.CreateSymbolicLink(parentLinkPath, Path.GetDirectoryName(directory.Path)!);
        var linkPath = directory.Path + "-link";
        Directory.CreateSymbolicLink(linkPath, Path.Combine(parentLinkPath, Path.GetFileName(directory.Path)));

        try
        {
            var outputPath = Path.Combine(directory.Path, "output.json");

            var actual = Program.Main([linkPath, "--recursive", "--output", outputPath, "--output-format:json"]);
            Assert.Equal(0, actual);

            using var output = JsonDocument.Parse(File.ReadAllText(outputPath));
            var reportedNames = output.RootElement.GetProperty("Projects").EnumerateArray()
                .Select(project => Path.GetFileName(project.GetProperty("FilePath").GetString()))
                .Order(StringComparer.Ordinal)
                .ToList();

            Assert.Equal(["A.csproj", "B.csproj"], reportedNames);
        }
        finally
        {
            Directory.Delete(linkPath);
            Directory.Delete(parentLinkPath);
        }
    }

    [Fact]
    public static void Can_Upgrade_Version_Range_Held_In_Variable()
    {
        using var directory = TestSetup("version-range-variables");

        var actual = Program.Main([directory.Path, "--upgrade"]);
        Assert.Equal(0, actual);

        var content = File.ReadAllText(Path.Combine(directory.Path, "version-range-variables.csproj"));
        Assert.Contains("Version=\"$(FakeJsonVersion)\"", content);
        Assert.Contains("<FakeJsonVersion>[12.0.3, 13.0.0)</FakeJsonVersion>", content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void Can_Upgrade_CPM_Version_Ranges(bool noRestore)
    {
        using var directory = TestSetup("version-range-cpm");

        List<string> args = [directory.Path, "--upgrade"];
        if (noRestore)
        {
            args.Add("--no-restore");
        }

        var actual = Program.Main([.. args]);
        Assert.Equal(0, actual);

        var props = XDocument.Load(Path.Combine(directory.Path, "Directory.Packages.props"));
        var packageVersions = props.Descendants("PackageVersion")
            .ToDictionary(e => (string)e.Attribute("Include"), e => (string)e.Attribute("Version"));

        Assert.Equal("$(FakeJsonVersion)", packageVersions["DotNetOutdated.Fake.Json"]);
        Assert.Equal("[12.0.3, 13.0.0)", (string)props.Descendants("FakeJsonVersion").Single());

        Assert.Equal("[6.0.1, 7.0.0)", packageVersions["DotNetOutdated.Fake.TextJson"]);
    }

    // #561: upgrading a transitive dependency under central package management must reference it from the project
    // without a version and put the version in Directory.Packages.props, or restore fails with NU1008.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void Can_Upgrade_Transitive_Package_With_CPM(bool noRestore)
    {
        using var project = TestSetup("transitive-cpm");

        var actual = Program.Main([.. UpgradeArgs(project.Path, noRestore, "--transitive", "--include", "DotNetOutdated.Fake.DependencyInjection")]);

        Assert.Equal(0, actual);
        var reference = PackageReference(Path.Combine(project.Path, "transitive-cpm.csproj"), "DotNetOutdated.Fake.DependencyInjection");
        Assert.Null(reference.Attribute("Version"));
        Assert.Null(reference.Attribute("VersionOverride"));
        var versions = PackageVersions(Path.Combine(project.Path, "Directory.Packages.props"), "PackageVersion");
        Assert.Equal("10.0.0", versions["DotNetOutdated.Fake.DependencyInjection"]);
        Assert.Equal("6.0.0", versions["DotNetOutdated.Fake.Logging"]);
        AssertRestores(project.Path);
    }

    // A transitive dependency of a package referenced from Directory.Build.props is added to the project itself.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void Can_Upgrade_Transitive_Package_Of_Directory_Build_Props_Reference(bool noRestore)
    {
        using var project = TestSetup("transitive-build-props");
        var propsPath = Path.Combine(project.Path, "Directory.Build.props");
        var originalProps = File.ReadAllText(propsPath);

        var actual = Program.Main([.. UpgradeArgs(project.Path, noRestore, "--transitive", "--include", "DotNetOutdated.Fake.DependencyInjection")]);

        Assert.Equal(0, actual);
        var reference = PackageReference(Path.Combine(project.Path, "transitive-build-props.csproj"), "DotNetOutdated.Fake.DependencyInjection");
        Assert.Equal("10.0.0", (string?)reference.Attribute("Version"));
        Assert.Equal(originalProps, File.ReadAllText(propsPath));
        AssertRestores(project.Path);
    }

    // #301: packages, including pinned transitive dependencies, whose version is in Directory.Build.props are upgraded
    // there; `dotnet add package` can't edit them ("Cannot edit items in imported files").
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void Can_Upgrade_Packages_Pinned_In_Directory_Build_Props(bool noRestore)
    {
        using var project = TestSetup("build-props-pinned");
        var projectPath = Path.Combine(project.Path, "build-props-pinned.csproj");
        var originalProject = File.ReadAllText(projectPath);

        var actual = Program.Main([.. UpgradeArgs(project.Path, noRestore)]);

        Assert.Equal(0, actual);
        var versions = PackageVersions(Path.Combine(project.Path, "Directory.Build.props"), "PackageReference");
        Assert.Equal("10.0.0", versions["DotNetOutdated.Fake.Logging"]);
        Assert.Equal("10.0.0", versions["DotNetOutdated.Fake.DependencyInjection"]);
        Assert.Equal(originalProject, File.ReadAllText(projectPath));
        AssertRestores(project.Path);
    }

    // A restore warning the project treats as an error, such as the audit warning for a vulnerable package, doesn't stop
    // the analysis. The fixtures ask for a version the fake feed doesn't have, as no fake package has an advisory.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void Can_Analyze_Project_With_Restore_Warning_As_Error(bool noRestore)
    {
        using var project = TestSetup("warnings-as-errors");

        AssertReportsOutdatedFakeJson(project.Path, project.Path, noRestore);
    }

    [RequiresFileBasedAppSdk]
    public static void Can_Analyze_File_Based_App_With_Restore_Warning_As_Error()
    {
        using var project = TestSetup("file-based-app-warnings-as-errors");

        AssertReportsOutdatedFakeJson(Path.Combine(project.Path, "app.cs"), project.Path, noRestore: false);
    }

    [Fact]
    public static void Can_Upgrade_Project_With_Restore_Warning_As_Error()
    {
        using var project = TestSetup("warnings-as-errors");

        var actual = Program.Main([project.Path, "--upgrade"]);

        Assert.Equal(0, actual);
        var reference = PackageReference(Path.Combine(project.Path, "warnings-as-errors.csproj"), "DotNetOutdated.Fake.Json");
        Assert.Equal("13.0.4", (string?)reference.Attribute("Version"));
        AssertRestores(project.Path);
    }

    private static void AssertReportsOutdatedFakeJson(string path, string outputDirectory, bool noRestore)
    {
        var outputPath = Path.Combine(outputDirectory, "output.json");
        List<string> args = [path, "--output", outputPath, "--output-format:json"];
        if (noRestore)
        {
            args.Add("--no-restore");
        }

        Assert.Equal(0, Program.Main([.. args]));

        using var output = JsonDocument.Parse(File.ReadAllText(outputPath));
        var dependency = Assert.Single(
            Assert.Single(output.RootElement.GetProperty("Projects").EnumerateArray())
                .GetProperty("TargetFrameworks")
                .EnumerateArray()
                .SelectMany(targetFramework => targetFramework.GetProperty("Dependencies").EnumerateArray()));
        Assert.Equal("DotNetOutdated.Fake.Json", dependency.GetProperty("Name").GetString());
        Assert.Equal("11.0.1", dependency.GetProperty("ResolvedVersion").GetString());
        Assert.Equal("13.0.4", dependency.GetProperty("LatestVersion").GetString());
    }

    private static List<string> UpgradeArgs(string path, bool noRestore, params string[] extra)
    {
        List<string> args = [path, "--upgrade", .. extra];
        if (noRestore)
        {
            args.Add("--no-restore");
        }

        return args;
    }

    private static XElement PackageReference(string projectPath, string packageName) =>
        XDocument.Load(projectPath).Descendants("PackageReference")
            .Single(e => string.Equals((string?)e.Attribute("Include"), packageName, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, string?> PackageVersions(string path, string elementName) =>
        XDocument.Load(path).Descendants(elementName)
            .ToDictionary(e => (string)e.Attribute("Include")!, e => (string?)e.Attribute("Version"), StringComparer.OrdinalIgnoreCase);

    // The upgraded project must still restore: NuGet rejects a PackageReference version under central package
    // management (NU1008).
    private static void AssertRestores(string directory)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", "restore")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output);
    }

    // Calls the MCP update_package tool, with no "kind", through the real services and returns the tool result.
    private static JsonElement CallMcpUpdatePackage(string projectPath, string packageName, string version, string framework)
    {
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddDotNetOutdated()
            .BuildServiceProvider();

        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "update_package",
                arguments = new { projectPath, packageName, version, framework },
            },
        });

        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(request + "\n"));
        using var output = new MemoryStream();
        var server = new McpServer(
            services,
            services.GetRequiredService<IProjectDiscoveryService>(),
            services.GetRequiredService<IReferenceUpgrader>(),
            services.GetRequiredService<IOutdatedDependencyService>(),
            input,
            output);

        server.RunAsync().GetAwaiter().GetResult();

        using var response = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(output.ToArray()));
        return response.RootElement.GetProperty("result").Clone();
    }

    [Fact]
    public static void Reports_Version_Range_Without_Lower_Bound_Instead_Of_Connectivity_Error()
    {
        using var directory = TestSetup("version-range-no-lower-bound");

        var (exitCode, output) = RunAndCaptureOutput(directory.Path);

        Assert.Equal(0, exitCode);
        Assert.Contains(
            "The latest version of DotNetOutdated.Fake.Json can't be determined because its version range (, 12.0.1] has no lower bound.",
            output,
            StringComparison.Ordinal);
        Assert.DoesNotContain("NuGet servers", output, StringComparison.Ordinal);
        Assert.DoesNotContain("DOTNET_HOST_PATH", output, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Output) RunAndCaptureOutput(string path)
        => RunAndCaptureOutput([path]);

    private static (int ExitCode, string Output) RunAndCaptureOutput(string[] args)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(output);
        try
        {
            var exitCode = Program.Main(args);
            return (exitCode, output.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private static TemporaryDirectory TestSetup(string testProjectName)
    {
        var solutionRoot = typeof(EndToEndTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>().First((p) => p.Key is "SolutionRoot")
            .Value;

        var projectPath = Path.Combine(solutionRoot, "test-projects", testProjectName);

        var temp = new TemporaryDirectory();

        foreach (var source in Directory.GetFiles(projectPath, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(temp.Path, Path.GetRelativePath(projectPath, source));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (Path.GetFileName(source) == "packages.lock.json")
            {
                File.WriteAllText(destination, FillContentHashes(File.ReadAllText(source)));
            }
            else
            {
                File.Copy(source, destination);
            }
        }

        // Packages come from the local fake feed, so results don't change when packages are published upstream.
        File.WriteAllText(Path.Combine(temp.Path, "NuGet.Config"), TestPackageFeed.NuGetConfig);

        return temp;
    }

    // Lock files in test-projects hold "{{hash:Id/Version}}" in place of the content hash of a fake package.
    private static string FillContentHashes(string lockFile) =>
        System.Text.RegularExpressions.Regex.Replace(
            lockFile,
            @"\{\{hash:(?<id>[^/]+)/(?<version>[^}]+)\}\}",
            match => TestPackageFeed.ContentHash(match.Groups["id"].Value, match.Groups["version"].Value));

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = CreateTempSubdirectory();

        public string Path => _directory.FullName;

        public void Dispose()
        {
            try
            {
                _directory.Delete(recursive: true);
            }
            catch (Exception)
            {
                // Ignore
            }
        }

        public bool Exists() => _directory.Exists;

        private static DirectoryInfo CreateTempSubdirectory()
        {
            const string Prefix = "dotnet-bumper-";
            return Directory.CreateTempSubdirectory(Prefix);
        }
    }
}
