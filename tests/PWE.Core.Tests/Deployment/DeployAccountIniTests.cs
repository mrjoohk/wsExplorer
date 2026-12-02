using PWE.Core.Application.Deployment;

namespace PWE.Core.Tests.Deployment;

public sealed class DeployAccountIniTests
{
    [Fact]
    public void ParsesSectionsCommentsQuotesAndPasswordCharacters()
    {
        var parsed = DeployAccountIni.Parse(
            "﻿; header comment\r\n" +
            "# another\r\n" +
            "[192.168.0.10]\r\n" +
            "user = .\\admin\r\n" +
            "password = p;a#s=s\r\n" +
            "label = 시험장 1\r\n" +
            "\r\n" +
            "[ PC-02 ]\n" +
            "USER=DOMAIN\\deploy\n" +
            "password=\"  spaced  \"\n" +
            "[[fe80::1]]\n" +
            "user=me@corp\n");
        Assert.Empty(parsed.Problems);
        Assert.Equal(3, parsed.Entries.Count);
        var first = parsed.Entries[0];
        Assert.Equal(("192.168.0.10", @".\admin", "p;a#s=s", "시험장 1", 3), (first.Host, first.UserName, first.Password, first.Label, first.Line));
        Assert.Equal(("PC-02", @"DOMAIN\deploy", "  spaced  "), (parsed.Entries[1].Host, parsed.Entries[1].UserName, parsed.Entries[1].Password));
        Assert.Equal("fe80::1", parsed.Entries[2].Host);
        Assert.Null(parsed.Entries[2].Password);
        Assert.Null(parsed.Entries[2].Label);
    }

    [Fact]
    public void ReportsBadSectionsByLineWithoutValues()
    {
        var parsed = DeployAccountIni.Parse(string.Join("\n",
            "user=orphan",              // 1: outside a section
            "[10.0.0.1]",               // 2
            "user=.\\a",
            "password=Secret1",
            "colour=blue",              // 5: unknown key
            "[10.0.0.1]",               // 6: duplicate
            "user=.\\b",
            "[1.2.3]",                  // 8: not a host
            "user=.\\c",
            "[10.0.0.2]",               // 10: no user
            "password=Secret2",
            "[10.0.0.3]",               // 12: bad user
            "user=a\\b\\c",
            "[10.0.0.4",                // 14: no closing bracket
            "novalue"));                // 15
        Assert.Equal(["10.0.0.1"], parsed.Entries.Select(e => e.Host));
        Assert.Equal(".\\a", parsed.Entries[0].UserName);
        string[] expected = ["1행", "5행", "6행", "8행", "10행", "12행", "14행", "15행"];
        Assert.Equal(expected.Length, parsed.Problems.Count);
        for (int i = 0; i < expected.Length; i++) Assert.StartsWith(expected[i], parsed.Problems[i]);
        Assert.DoesNotContain(parsed.Problems, p => p.Contains("Secret") || p.Contains("blue"));
    }

    [Fact]
    public void AccountIdIsStablePerHostIgnoringCase()
    {
        Assert.Equal(DeployAccountIni.AccountIdFor("PC-02"), DeployAccountIni.AccountIdFor("pc-02"));
        Assert.NotEqual(DeployAccountIni.AccountIdFor("10.0.0.1"), DeployAccountIni.AccountIdFor("10.0.0.2"));
        Assert.NotEqual(Guid.Empty, DeployAccountIni.AccountIdFor("10.0.0.1"));
    }

    [Fact]
    public void TemplateHasNoActiveEntries() => Assert.Empty(DeployAccountIni.Parse(DeployAccountIni.Template).Entries);
}
