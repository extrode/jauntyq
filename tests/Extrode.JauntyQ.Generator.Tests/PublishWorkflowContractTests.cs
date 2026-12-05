using System.Text.RegularExpressions;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class PublishWorkflowContractTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "JauntyQ.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    // Normalized so the line-anchored patterns below hold on a CRLF checkout too.
    private static string Workflow() =>
        File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", "release.yml"))
            .Replace("\r\n", "\n");

    private static string RootProps() =>
        File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props"))
            .Replace("\r\n", "\n");

    private static string PublishJob()
    {
        var m = Regex.Match(Workflow(), @"(?ms)^  release:\n(.*?)(?=^  \S|\z)");
        Assert.True(m.Success, "release.yml has no release job");
        return m.Groups[1].Value;
    }

    [Fact]
    public void PublishJob_RunsInThePackagesEnvironment()
    {
        Assert.Matches(@"(?m)^\s+environment:\s*packages\s*$", PublishJob());
    }

    [Fact]
    public void PublishJob_RequestsAnOidcToken()
    {
        Assert.Matches(@"(?m)^\s+id-token:\s*write", PublishJob());
    }

    [Fact]
    public void PublishJob_LogsInToNuGetOrgWithTrustedPublishing()
    {
        Assert.Matches(@"uses: NuGet/login@[0-9a-f]{40}\b", PublishJob());
        Assert.Contains("https://api.nuget.org/v3/index.json", PublishJob());
    }

    [Fact]
    public void PublishJob_MarksPreOneAndSemVerPreReleaseTagsAsPreRelease()
    {
        var job = PublishJob();
        Assert.Matches(@"(?m)^\s+v0\.\*\|\*-\*\) prerelease=""--prerelease"" ;;\s*$", job);
        Assert.Matches(@"(?m)^\s+gh release create .* \$prerelease\s*$", job);
    }

    [Fact]
    public void PublishJob_NuGetOrgPushAllowsASlowUpload()
    {
        var uncommented = Regex.Replace(PublishJob(), @"(?m)^\s*#.*\n?", "");
        var pushes = Regex.Matches(uncommented, @"dotnet nuget push(?:[^\n]*\\\n)*[^\n]*")
            .Select(m => m.Value)
            .Where(cmd => cmd.Contains("api.nuget.org"))
            .ToArray();

        var nugetOrgPush = Assert.Single(pushes);
        Assert.Matches(@"--timeout\s+900\b", nugetOrgPush);
    }

    [Fact]
    public void Workflow_KeepsNoLongLivedApiKey()
    {
        Assert.DoesNotMatch(@"secrets\.NUGET", Workflow());
    }

    [Fact]
    public void PublishJob_AlsoPushesToGitHubPackages()
    {
        Assert.Contains("nuget.pkg.github.com", PublishJob());
        Assert.Contains("secrets.GITHUB_TOKEN", PublishJob());
        Assert.Matches(@"(?m)^\s+packages:\s*write\b", PublishJob());
    }

    [Fact]
    public void Workflow_GuardsTheTagAgainstThePropsVersion()
    {
        Assert.Contains("<Version>", Workflow());
        Assert.Contains("GITHUB_REF_NAME#v", Workflow());
    }

    [Fact]
    public void Workflow_TriggersOnVersionTagsOnly()
    {
        Assert.Matches(@"(?ms)^on:\n  push:\n    tags: \['v\*'\]", Workflow());
        Assert.DoesNotMatch(@"(?m)^    branches:", Workflow());
    }

    [Fact]
    public void Packages_DeclareTheIslRLicenceFile()
    {
        Assert.Contains("<PackageLicenseFile>LICENSE.md</PackageLicenseFile>", RootProps());
        Assert.Contains("<PackageRequireLicenseAcceptance>false</PackageRequireLicenseAcceptance>", RootProps());
    }

    [Theory]
    [InlineData("LICENSE.md")]
    [InlineData("EXCEPTION.md")]
    [InlineData("NOTICE.md")]
    public void Packages_CarryTheLicenceDocument(string file)
    {
        Assert.Matches(
            $@"<None Include=""\$\(MSBuildThisFileDirectory\){Regex.Escape(file)}"" Pack=""true""",
            RootProps());
        Assert.True(File.Exists(Path.Combine(RepoRoot(), file)), file + " is missing from the repository root");
    }

    [Fact]
    public void Packages_NameNoPrivateLicenceFile()
    {
        Assert.DoesNotContain("LICENSE-EULA", RootProps());
        Assert.DoesNotContain("LICENSE-OUTPUT-EXCEPTION", RootProps());
    }
}
