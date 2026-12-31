using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace LeadRadar.Tests;

public sealed class ArchitectureGuardTests
{
    [Fact]
    public void LeadRadarCore_MustHaveZeroThirdPartyPackageReferences()
    {
        var repoRoot = FindRepoRoot();
        var coreCsproj = Path.Combine(repoRoot, "src", "LeadRadar.Core", "LeadRadar.Core.csproj");
        Assert.True(File.Exists(coreCsproj), $"Missing {coreCsproj}");

        var doc = XDocument.Load(coreCsproj);
        var packageRefs = doc.Descendants("PackageReference").ToList();
        var projectRefs = doc.Descendants("ProjectReference").ToList();

        Assert.Empty(packageRefs);
        Assert.Empty(projectRefs);
    }

    [Fact]
    public void LeadRadarCore_SourceFiles_MustNotImportForbiddenNamespaces()
    {
        var repoRoot = FindRepoRoot();
        var coreDir = Path.Combine(repoRoot, "src", "LeadRadar.Core");
        var forbiddenPrefixes = new[]
        {
            "using Microsoft.Data.Sqlite",
            "using Microsoft.Extensions.",
            "using System.Net.Http",
            "using LeadRadar.Infrastructure",
            "using LeadRadar.Cli"
        };

        var csFiles = Directory.GetFiles(coreDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

        foreach (var file in csFiles)
        {
            var content = File.ReadAllText(file);
            foreach (var forbidden in forbiddenPrefixes)
            {
                Assert.DoesNotContain(forbidden, content, StringComparison.Ordinal);
            }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LeadRadar.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate LeadRadar.sln from test base directory.");
    }
}
