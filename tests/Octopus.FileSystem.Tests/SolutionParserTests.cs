using System.Net;
using System.Text;
using Octopus.FileSystem.Solutions;

namespace Octopus.FileSystem.Tests;

public sealed class SolutionParserTests
{
    [Fact]
    public void Parse_Slnx_ParsesNestedFoldersFilesProjectsAndCrossPlatformPaths()
    {
        var slnx = """
            <Solution>
              <Folder Name="/Solution Items/">
                <File Path="Directory.Build.props" />
                <File Path="docs\README.md" />
              </Folder>
              <Folder Name="/src/">
                <Project Path="src/App/App.csproj" />
                <Folder Name="nested">
                  <Project Path="src\nested\Lib.fsproj" />
                </Folder>
              </Folder>
              <Folder Name="/src/core/">
                <Project Path="src/core/Core.csproj" />
                <File Path="src/core/notes.txt" />
              </Folder>
              <Project Path="..\Shared\Shared.csproj" />
            </Solution>
            """;

        var unixDoc = SolutionParser.Parse("/workspace/repo/MyApp.slnx", slnx);

        Assert.Equal("/workspace/repo/MyApp.slnx", unixDoc.Path);
        Assert.Equal("MyApp", unixDoc.Name);

        var solutionItems = Assert.Single(unixDoc.Folders, f => f.Name == "Solution Items");
        Assert.Null(solutionItems.ParentId);
        Assert.Equal(["/workspace/repo/Directory.Build.props", "/workspace/repo/docs/README.md"], solutionItems.Items);

        var srcFolder = Assert.Single(unixDoc.Folders, f => f.Name == "src");
        Assert.Null(srcFolder.ParentId);

        var nestedFolder = Assert.Single(unixDoc.Folders, f => f.Name == "nested");
        Assert.Equal(srcFolder.Id, nestedFolder.ParentId);

        var coreFolder = Assert.Single(unixDoc.Folders, f => f.Name == "core");
        Assert.Equal(srcFolder.Id, coreFolder.ParentId);
        Assert.Equal(["/workspace/repo/src/core/notes.txt"], coreFolder.Items);

        Assert.Equal(4, unixDoc.Projects.Count);

        var app = Assert.Single(unixDoc.Projects, p => p.Name == "App");
        Assert.Equal("src/App/App.csproj", app.RelativePath);
        Assert.Equal("/workspace/repo/src/App/App.csproj", app.FullPath);
        Assert.Equal(srcFolder.Id, app.FolderId);

        var lib = Assert.Single(unixDoc.Projects, p => p.Name == "Lib");
        Assert.Equal("src/nested/Lib.fsproj", lib.RelativePath);
        Assert.Equal("/workspace/repo/src/nested/Lib.fsproj", lib.FullPath);
        Assert.Equal(nestedFolder.Id, lib.FolderId);

        var core = Assert.Single(unixDoc.Projects, p => p.Name == "Core");
        Assert.Equal(coreFolder.Id, core.FolderId);

        var shared = Assert.Single(unixDoc.Projects, p => p.Name == "Shared");
        Assert.Null(shared.FolderId);
        Assert.Equal("../Shared/Shared.csproj", shared.RelativePath);
        Assert.Equal("/workspace/Shared/Shared.csproj", shared.FullPath);

        // Verify Windows remote path resolution without relying on local OS disk APIs.
        var winDoc = SolutionParser.Parse(@"C:\work\repo\MyApp.slnx", slnx);
        var winApp = Assert.Single(winDoc.Projects, p => p.Name == "App");
        Assert.Equal(@"C:\work\repo\src\App\App.csproj", winApp.FullPath);

        var winShared = Assert.Single(winDoc.Projects, p => p.Name == "Shared");
        Assert.Equal(@"C:\work\Shared\Shared.csproj", winShared.FullPath);

        var winSolutionItems = Assert.Single(winDoc.Folders, f => f.Name == "Solution Items");
        Assert.Equal([@"C:\work\repo\Directory.Build.props", @"C:\work\repo\docs\README.md"], winSolutionItems.Items);
    }

    [Fact]
    public void Parse_Slnx_ParsesRealOctopusSolution()
    {
        var repoRoot = FindRepoRoot();
        var slnxPath = Path.Combine(repoRoot, "Octopus.slnx");
        var content = File.ReadAllText(slnxPath);

        var doc = SolutionParser.Parse(slnxPath, content);

        Assert.Equal("Octopus", doc.Name);
        var srcFolder = Assert.Single(doc.Folders, f => f.Name == "src");
        var testsFolder = Assert.Single(doc.Folders, f => f.Name == "tests");
        Assert.Null(srcFolder.ParentId);
        Assert.Null(testsFolder.ParentId);

        var fsProj = Assert.Single(doc.Projects, p => p.Name == "Octopus.FileSystem");
        Assert.Equal(srcFolder.Id, fsProj.FolderId);
        Assert.Equal("src/Octopus.FileSystem/Octopus.FileSystem.csproj", fsProj.RelativePath);
        Assert.EndsWith("Octopus.FileSystem.csproj", fsProj.FullPath, StringComparison.Ordinal);

        var fsTestsProj = Assert.Single(doc.Projects, p => p.Name == "Octopus.FileSystem.Tests");
        Assert.Equal(testsFolder.Id, fsTestsProj.FolderId);
        Assert.True(doc.Projects.Count >= 40);
    }

    [Fact]
    public void Parse_ClassicSln_ParsesFoldersSolutionItemsAndNestedProjects()
    {
        var sln = """
            Microsoft Visual Studio Solution File, Format Version 12.00
            # Visual Studio Version 17
            Project("{2150e333-8fdc-42a3-9474-1a3956d46de8}") = "src", "src", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "core", "core", "{22222222-2222-2222-2222-222222222222}"
            	ProjectSection(SolutionItems) = preProject
            		Directory.Build.props = Directory.Build.props
            		docs\architecture.md = docs\architecture.md
            	EndProjectSection
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "MyApp.Core", "src\MyApp.Core\MyApp.Core.csproj", "{33333333-3333-3333-3333-333333333333}"
            EndProject
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "MyApp.Cli", "tools\MyApp.Cli\MyApp.Cli.csproj", "{44444444-4444-4444-4444-444444444444}"
            EndProject
            Global
            	GlobalSection(NestedProjects) = preSolution
            		{22222222-2222-2222-2222-222222222222} = {11111111-1111-1111-1111-111111111111}
            		{33333333-3333-3333-3333-333333333333} = {22222222-2222-2222-2222-222222222222}
            	EndGlobalSection
            EndGlobal
            """;

        var doc = SolutionParser.Parse("/repos/demo/Demo.sln", sln);

        Assert.Equal("Demo", doc.Name);
        Assert.Equal(2, doc.Folders.Count);
        Assert.Equal(2, doc.Projects.Count);

        var srcFolder = Assert.Single(doc.Folders, f => f.Name == "src");
        Assert.Equal("11111111-1111-1111-1111-111111111111", srcFolder.Id);
        Assert.Null(srcFolder.ParentId);

        var coreFolder = Assert.Single(doc.Folders, f => f.Name == "core");
        Assert.Equal("22222222-2222-2222-2222-222222222222", coreFolder.Id);
        Assert.Equal(srcFolder.Id, coreFolder.ParentId);
        Assert.Equal(["/repos/demo/Directory.Build.props", "/repos/demo/docs/architecture.md"], coreFolder.Items);

        var coreProject = Assert.Single(doc.Projects, p => p.Name == "MyApp.Core");
        Assert.Equal("33333333-3333-3333-3333-333333333333", coreProject.Id);
        Assert.Equal("src/MyApp.Core/MyApp.Core.csproj", coreProject.RelativePath);
        Assert.Equal("/repos/demo/src/MyApp.Core/MyApp.Core.csproj", coreProject.FullPath);
        Assert.Equal(coreFolder.Id, coreProject.FolderId);
        Assert.Equal("FAE04EC0-301F-11D3-BF4B-00C04F79EFBC", coreProject.TypeId);

        var cliProject = Assert.Single(doc.Projects, p => p.Name == "MyApp.Cli");
        Assert.Null(cliProject.FolderId);
        Assert.Equal("tools/MyApp.Cli/MyApp.Cli.csproj", cliProject.RelativePath);
        Assert.Equal("/repos/demo/tools/MyApp.Cli/MyApp.Cli.csproj", cliProject.FullPath);
    }

    [Fact]
    public void MsBuildProjectParser_ParsesFrameworksExecutableReferencesAndCentralPackages()
    {
        var propsXml = """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="4.2.0" />
                <PackageVersion Include="xunit.v3" Version="3.2.2" />
              </ItemGroup>
            </Project>
            """;

        var centralVersions = MsBuildProjectParser.ParseDirectoryPackagesProps(propsXml);
        Assert.Equal("4.2.0", centralVersions["serilog"]);
        Assert.Equal("3.2.2", centralVersions["XUNIT.V3"]);

        var csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="serilog" />
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageReference Include="xunit.v3" VersionOverride="3.3.0-preview.1" />
                <PackageReference Include="Unlisted.Pkg" />
              </ItemGroup>
              <ItemGroup>
                <ProjectReference Include="..\MyApp.Core\MyApp.Core.csproj" />
                <ProjectReference Include="../MyApp.Platform/MyApp.Platform.csproj" />
              </ItemGroup>
            </Project>
            """;

        var info = MsBuildProjectParser.Parse("/repo/src/MyApp.Cli/MyApp.Cli.csproj", csproj, centralVersions);

        Assert.Equal("/repo/src/MyApp.Cli/MyApp.Cli.csproj", info.FullPath);
        Assert.Equal("MyApp.Cli", info.Name);
        Assert.Equal("Exe", info.OutputType);
        Assert.True(info.IsExecutable);
        Assert.Equal(["net10.0", "net11.0"], info.TargetFrameworks);

        Assert.Equal(4, info.Packages.Count);

        var serilog = Assert.Single(info.Packages, p => p.Id == "serilog");
        Assert.Equal("4.2.0", serilog.Version);
        Assert.True(serilog.IsCentrallyManaged);

        var newtonsoft = Assert.Single(info.Packages, p => p.Id == "Newtonsoft.Json");
        Assert.Equal("13.0.3", newtonsoft.Version);
        Assert.False(newtonsoft.IsCentrallyManaged);

        var xunit = Assert.Single(info.Packages, p => p.Id == "xunit.v3");
        Assert.Equal("3.3.0-preview.1", xunit.Version);
        Assert.False(xunit.IsCentrallyManaged);

        var unlisted = Assert.Single(info.Packages, p => p.Id == "Unlisted.Pkg");
        Assert.Null(unlisted.Version);
        Assert.False(unlisted.IsCentrallyManaged);

        Assert.Equal(
            ["/repo/src/MyApp.Core/MyApp.Core.csproj", "/repo/src/MyApp.Platform/MyApp.Platform.csproj"],
            info.ProjectReferences);
    }

    [Fact]
    public void MsBuildProjectParser_ClassLibraryIsNotExecutable_AndWinExeIsExecutable()
    {
        var libXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """;
        var libInfo = MsBuildProjectParser.Parse(@"C:\repo\src\Lib\Lib.csproj", libXml);
        Assert.False(libInfo.IsExecutable);
        Assert.Null(libInfo.OutputType);
        Assert.Equal(["net11.0"], libInfo.TargetFrameworks);

        var winExeXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>winexe</OutputType>
                <TargetFramework>net11.0-windows</TargetFramework>
              </PropertyGroup>
            </Project>
            """;
        var winExeInfo = MsBuildProjectParser.Parse(@"C:\repo\src\Gui\Gui.csproj", winExeXml);
        Assert.True(winExeInfo.IsExecutable);
        Assert.Equal("winexe", winExeInfo.OutputType);
    }

    [Fact]
    public void MsBuildProjectParser_FindNearestDirectoryPackagesProps_WalksUpward()
    {
        using var tree = new TempTree();
        var propsPath = tree.File("Directory.Packages.props", "<Project />");
        var deepDir = tree.Dir(Path.Combine("src", "App", "Sub"));

        var found = MsBuildProjectParser.FindNearestDirectoryPackagesProps(deepDir);

        Assert.Equal(propsPath, found);
    }

    [Fact]
    public async Task NuGetSearchClient_QueriesEndpointAndDeserializesResults()
    {
        Uri? capturedUri = null;
        var json = """
            {
              "totalHits": 2,
              "data": [
                {
                  "id": "Serilog",
                  "version": "4.2.0",
                  "description": "Simple .NET logging with fully-structured events",
                  "totalDownloads": 987654321,
                  "versions": [
                    { "version": "4.0.0", "downloads": 1000 },
                    { "version": "4.2.0", "downloads": 2000 }
                  ]
                },
                {
                  "id": "Serilog.Sinks.Console",
                  "version": "6.0.0",
                  "description": null,
                  "totalDownloads": 123456
                }
              ]
            }
            """;

        using var handler = new StubHttpMessageHandler(request =>
        {
            capturedUri = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        using var httpClient = new HttpClient(handler);
        using var client = new NuGetSearchClient(httpClient);

        var results = await client.SearchAsync(
            "Serilog logging",
            includePrerelease: true,
            take: 15,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(capturedUri);
        Assert.Equal(
            "https://azuresearch-usnc.nuget.org/query?q=Serilog%20logging&prerelease=true&take=15",
            capturedUri.AbsoluteUri);

        Assert.Equal(2, results.Count);

        Assert.Equal("Serilog", results[0].Id);
        Assert.Equal("4.2.0", results[0].Version);
        Assert.Equal("Simple .NET logging with fully-structured events", results[0].Description);
        Assert.Equal(987654321L, results[0].TotalDownloads);
        Assert.Equal(["4.0.0", "4.2.0"], results[0].Versions);

        Assert.Equal("Serilog.Sinks.Console", results[1].Id);
        Assert.Equal("6.0.0", results[1].Version);
        Assert.Null(results[1].Description);
        Assert.Equal(123456L, results[1].TotalDownloads);
        Assert.Equal(["6.0.0"], results[1].Versions);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Octopus.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Octopus.slnx from test base directory.");
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
