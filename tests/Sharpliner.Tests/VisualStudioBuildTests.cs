using System.Diagnostics;
using System.Runtime.Versioning;
using System.Reflection;
using System.Xml.Linq;

namespace Sharpliner.Tests;

public class VisualStudioBuildTests
{
    [VisualStudioFact]
    public async Task TwoConsecutiveRebuildsReleaseOutputAssemblies()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Sharpliner build tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var version = new FrameworkName(typeof(VisualStudioBuildTests).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName).Version;
            var framework = $"net{version.Major}.{version.Minor}";
            var dependencies = new[] { "Sharpliner.dll", "Sharpliner.Core.dll", "OneOf.dll", "YamlDotNet.dll" };
            var assemblyDirectory = Path.GetDirectoryName(typeof(PublishDefinitions).Assembly.Location)!;
            var project = Path.Combine(directory, "BuildProbe.csproj");

            // Consume the freshly built libraries and the real package target without downloading a package.
            new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup",
                    new XElement("TargetFramework", framework),
                    new XElement("RestoreConfigFile", Path.Combine(directory, "NuGet.Config"))),
                new XElement("ItemGroup", dependencies.Select(name =>
                    new XElement("Reference", new XAttribute("Include", Path.Combine(assemblyDirectory, name))))),
                new XElement("UsingTask", new XAttribute("TaskName", "Sharpliner.PublishDefinitions"),
                    new XAttribute("AssemblyFile", typeof(PublishDefinitions).Assembly.Location)),
                new XElement("Import", new XAttribute("Project",
                    Path.Combine(AppContext.BaseDirectory, "BuildIntegration", "Sharpliner.targets")))))
                .Save(project);
            await File.WriteAllTextAsync(Path.Combine(directory, "Directory.Build.props"), "<Project />");
            await File.WriteAllTextAsync(Path.Combine(directory, "Directory.Build.targets"), "<Project />");
            await File.WriteAllTextAsync(Path.Combine(directory, "NuGet.Config"),
                "<configuration><packageSources><clear /></packageSources></configuration>");
            await File.WriteAllTextAsync(Path.Combine(directory, "Pipeline.cs"), """
                using Sharpliner;
                using Sharpliner.AzureDevOps;

                public class BuildProbePipeline : PipelineDefinition
                {
                    public override string TargetFile => "pipeline.yml";
                    public override TargetPathType TargetPathType => TargetPathType.RelativeToCurrentDir;
                    public override Pipeline Pipeline => new();
                }
                """);

            // Ask the CLI which SDK it actually selected, rather than relying on VS 2022's
            // native resolver to discover a hosted-toolcache preview installation.
            var sdkInfo = await Run("dotnet", directory, null, "--info");
            var basePathLine = sdkInfo.Split('\n').FirstOrDefault(line => line.TrimStart().StartsWith("Base Path:", StringComparison.Ordinal));
            Assert.True(basePathLine is not null, $"dotnet --info did not report an SDK base path.\n{sdkInfo}");
            var sdkDirectory = basePathLine![(basePathLine.IndexOf(':') + 1)..].Trim();
            Assert.True(Directory.Exists(Path.Combine(sdkDirectory, "Sdks", "Microsoft.NET.Sdk", "Sdk")),
                $"The selected SDK does not contain Microsoft.NET.Sdk: {sdkDirectory}");
            await Run("dotnet", directory, sdkDirectory, "restore", project);
            for (var rebuild = 1; rebuild <= 2; rebuild++)
            {
                var yaml = Path.Combine(directory, "pipeline.yml");
                if (File.Exists(yaml))
                    File.Delete(yaml);

                // Use .NET Framework MSBuild to exercise the nested dotnet-build path.
                var output = await Run(VisualStudioFactAttribute.FindMSBuild()!, directory, sdkDirectory,
                    project, "/t:Rebuild", "/nr:false", "/v:minimal", "/nologo");
                Assert.Contains("trying dotnet build", output);
                Assert.True(File.Exists(yaml), $"Rebuild {rebuild} did not generate YAML.\n{output}");
                foreach (var name in dependencies.Prepend("BuildProbe.dll"))
                {
                    var path = Path.Combine(directory, "bin", "Debug", framework, name);
                    // Exclusive access detects lingering assembly locks immediately.
                    using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<string> Run(string executable, string directory, string? sdkDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        // A developer's node-reuse setting must not hide a regression in the nested command.
        startInfo.Environment.Remove("MSBUILDDISABLENODEREUSE");
        startInfo.Environment.Remove("MSBUILD_EXE_PATH");
        startInfo.Environment.Remove("MSBuildSDKsPath");
        startInfo.Environment.Remove("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR");
        startInfo.Environment.Remove("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER");
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        if (sdkDirectory is not null)
        {
            var sdksPath = Path.Combine(sdkDirectory, "Sdks");
            startInfo.Environment["MSBuildSDKsPath"] = sdksPath;
            startInfo.Environment["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR"] = sdkDirectory;
            startInfo.Environment["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(sdkDirectory));
        }
        // setup-dotnet installs SDKs outside Program Files on hosted Windows runners.
        // Give Visual Studio's resolver the same CLI installation used by the nested build.
        var dotnet = (startInfo.Environment["PATH"] ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => Path.Combine(path.Trim('"'), "dotnet.exe"))
            .FirstOrDefault(File.Exists);
        Assert.NotNull(dotnet);
        startInfo.Environment["DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR"] = Path.GetDirectoryName(dotnet)!;
        // The fixture uses no workloads; older VS resolvers may not understand a preview SDK's workload locators.
        startInfo.Environment["MSBuildEnableWorkloadResolver"] = "false";
        // Isolate NuGet configuration; the fixture has no package dependencies.
        startInfo.Environment["APPDATA"] = Path.Combine(directory, "appdata");
        Directory.CreateDirectory(startInfo.Environment["APPDATA"]!);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException($"{executable} exceeded the two-minute build timeout.");
        }
        var output = await stdout + Environment.NewLine + await stderr;
        Assert.True(process.ExitCode == 0, $"{executable} exited with code {process.ExitCode}.\n{output}");
        return output;
    }
}

public sealed class VisualStudioFactAttribute : FactAttribute
{
    public VisualStudioFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Requires Windows and Visual Studio MSBuild (.NET Framework).";
        else if (FindMSBuild() is null)
            Skip = "Visual Studio MSBuild is not installed.";
    }

    internal static string? FindMSBuild()
    {
        var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere))
            return null;
        var startInfo = new ProcessStartInfo(vswhere)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            Arguments = "-latest -prerelease -products * -requires Microsoft.Component.MSBuild -find MSBuild\\**\\MSBuild.exe",
        };
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var candidates = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(File.Exists).ToArray();
        // Match the x64 SDK installed by setup-dotnet, rather than selecting x86 MSBuild first.
        return candidates.FirstOrDefault(path => path.Contains("\\amd64\\", StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault();
    }
}
