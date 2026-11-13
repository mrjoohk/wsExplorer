using System.Text;
using PWE.Core.Application.Canonical;
using PWE.Core.Domain;

namespace PWE.Core.Tests.Canonical;

public sealed class CanonicalPolicyTests
{
    [Fact]
    public void TextDigestIgnoresNewlineStyleAndBom()
    {
        var lf = CanonicalPolicy.Digest("a.md", Encoding.UTF8.GetBytes("x\ny\n"));
        var crlf = CanonicalPolicy.Digest("a.md", Encoding.UTF8.GetBytes("x\r\ny\r\n"));
        var bom = CanonicalPolicy.Digest("a.md", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("x\ry\r")]);
        Assert.Equal(lf, crlf);
        Assert.Equal(lf, bom);
    }

    [Fact]
    public void BinaryDigestUsesRawBytes()
    {
        Assert.NotEqual(CanonicalPolicy.Digest("a.png", Encoding.UTF8.GetBytes("x\n")),
            CanonicalPolicy.Digest("a.png", Encoding.UTF8.GetBytes("x\r\n")));
    }

    [Fact]
    public void InvalidUtf8TextFallsBackToRawBytes()
    {
        byte[] bad = [0xFF, 0x0A];
        Assert.Equal(64, CanonicalPolicy.Digest("a.md", bad).Length);
        Assert.NotEqual(CanonicalPolicy.Digest("a.md", bad), CanonicalPolicy.Digest("a.md", [0xFF, 0x0D, 0x0A]));
    }

    [Theory]
    [InlineData("AGENTS.md", CanonicalDeployPolicy.CreateOnly)]
    [InlineData("CLAUDE.md", CanonicalDeployPolicy.CreateOnly)]
    [InlineData("GLOBAL_RULES.md", CanonicalDeployPolicy.Overwrite)]
    [InlineData("tools/graph_checks.py", CanonicalDeployPolicy.Overwrite)]
    [InlineData("tools/worklog/worklog_schema.py", CanonicalDeployPolicy.Overwrite)]
    [InlineData("policies/TRACEABILITY.md", CanonicalDeployPolicy.Overwrite)]
    [InlineData("graph/checks_config.template.json", CanonicalDeployPolicy.Overwrite)]
    [InlineData("README.md", CanonicalDeployPolicy.ReferenceOnly)]
    [InlineData("graph/edges.csv", CanonicalDeployPolicy.ReferenceOnly)]
    [InlineData("logs/files.jsonl", CanonicalDeployPolicy.ReferenceOnly)]
    [InlineData("skills-manifest.json", CanonicalDeployPolicy.ReferenceOnly)]
    [InlineData("anything/new.md", CanonicalDeployPolicy.ReferenceOnly)]
    public void TemplatePolicyIsConservativeByDefault(string path, CanonicalDeployPolicy expected) =>
        Assert.Equal(expected, CanonicalPolicy.TemplatePolicy(path));

    [Fact]
    public void ClassifyNeverReportsUnreadableFilesAsSame()
    {
        Assert.Equal(CanonicalFileStatus.Same, CanonicalPolicy.Classify("a", "a"));
        Assert.Equal(CanonicalFileStatus.Changed, CanonicalPolicy.Classify("", ""));
        Assert.Equal(CanonicalFileStatus.Changed, CanonicalPolicy.Classify("a", "b"));
        Assert.Equal(CanonicalFileStatus.MissingInProject, CanonicalPolicy.Classify("a", null));
        Assert.Equal(CanonicalFileStatus.ProjectOnly, CanonicalPolicy.Classify(null, "a"));
    }

    [Fact]
    public void ExcludesMatchWholePathSegments()
    {
        IReadOnlyList<string> excludes = ["runtime", "tests/"];
        Assert.True(CanonicalPolicy.IsExcluded("runtime/a.py", excludes));
        Assert.True(CanonicalPolicy.IsExcluded("tests", excludes));
        Assert.False(CanonicalPolicy.IsExcluded("runtime2/a.py", excludes));
        Assert.True(CanonicalPolicy.IsIgnored("scripts/__pycache__/x.cpython-312.pyc"));
    }

    [Fact]
    public void OnlyChangedOverwriteOrMissingCreatableEntriesDeploy()
    {
        CanonicalFileEntry Entry(CanonicalFileStatus status, CanonicalDeployPolicy policy, string? project = "p") =>
            new("g", "f", "f", "C:\\c\\f", "C:\\p\\f", status, policy, "c", project);
        Assert.True(Entry(CanonicalFileStatus.Changed, CanonicalDeployPolicy.Overwrite).CanDeploy);
        Assert.False(Entry(CanonicalFileStatus.Changed, CanonicalDeployPolicy.CreateOnly).CanDeploy);
        Assert.True(Entry(CanonicalFileStatus.MissingInProject, CanonicalDeployPolicy.CreateOnly, null).CanDeploy);
        Assert.False(Entry(CanonicalFileStatus.MissingInProject, CanonicalDeployPolicy.ReferenceOnly, null).CanDeploy);
        Assert.False(Entry(CanonicalFileStatus.Same, CanonicalDeployPolicy.Overwrite).CanDeploy);
        Assert.False(Entry(CanonicalFileStatus.Changed, CanonicalDeployPolicy.Overwrite, "").CanDeploy);
    }
}
