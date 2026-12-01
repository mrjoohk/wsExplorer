using System.Text.Json;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Deployment;

public sealed class DeploymentStoreRulesTests
{
    private static readonly string FakeBlob = Convert.ToBase64String(
        [0x01, 0x00, 0x00, 0x00, 0xD0, 0x8C, 0x9D, 0xDF, 0x01, 0x15, 0xD1, 0x11, 0x8C, 0x7A, 0x00, 0xC0, 0x4F, 0xC2, 0x97, 0xEB, 0x42, 0x43]);

    private static DeployProfile Profile(string name = "시험장", Guid? id = null) => new(id ?? Guid.NewGuid(), name, 0, DeployProfile.SmbProtocol,
        [new(Guid.NewGuid(), @"D:\work\app\bin", DeployItemKind.Directory, true), new(Guid.NewGuid(), @"\\nas\share\config.json", DeployItemKind.File)],
        [new(Guid.NewGuid(), "192.168.0.10", Guid.NewGuid()), new(Guid.NewGuid(), "192.168.0.10", DestinationOverride: @"other\app")],
        @"deploy\app", "!*.pdb", new());

    private static IReadOnlyList<AppError> Check(params DeployProfile[] profiles) => DeploymentStoreRules.ValidateProfiles(new(1, 0, profiles));
    private static IReadOnlyList<AppError> Check(params DeployAccount[] accounts) => DeploymentStoreRules.ValidateAccounts(new(1, 0, accounts));

    [Fact]
    public void CompleteAndDraftProfilesAreValid()
    {
        var draft = new DeployProfile(Guid.NewGuid(), "빈 프로필", 0, DeployProfile.SmbProtocol, [], [], "", "", new());
        Assert.Empty(Check(Profile(), draft));
    }

    [Fact]
    public void ProfileProblemsAreReported()
    {
        var p = Profile("Lab");
        Assert.NotEmpty(Check(p, Profile("LAB")));                                        // same name, case-insensitive
        Assert.NotEmpty(Check(p, Profile("다른 이름", p.Id)));                            // duplicate id
        Assert.NotEmpty(Check(p with { Name = " 앞 공백" }));
        Assert.NotEmpty(Check(p with { Protocol = "sftp" }));
        Assert.NotEmpty(Check(p with { DestinationPath = @"C:\deploy" }));
        Assert.NotEmpty(Check(p with { Options = new(MaxParallelTargets: 5) }));
        Assert.NotEmpty(Check(p with { Items = [new(Guid.NewGuid(), @"relative\path", DeployItemKind.File)] }));
        Assert.NotEmpty(Check(p with { Items = [new(Guid.NewGuid(), @"D:\a.txt", DeployItemKind.File, ContentsOnly: true)] }));
        Assert.NotEmpty(Check(p with { Items = [new(Guid.NewGuid(), @"D:\app", DeployItemKind.Directory), new(Guid.NewGuid(), @"d:\APP\", DeployItemKind.Directory)] }));
        Assert.NotEmpty(Check(p with { Targets = [new(Guid.NewGuid(), " 192.168.0.10")] }));
        Assert.NotEmpty(Check(p with { Targets = [new(Guid.NewGuid(), "pc", Guid.Empty)] }));
        Assert.NotEmpty(Check(p with { Targets = [new(Guid.NewGuid(), "pc"), new(Guid.NewGuid(), "pc", DestinationOverride: "deploy/app/")] }));
        Assert.NotEmpty(Check(p with { Targets = [new(Guid.NewGuid(), "pc", DestinationOverride: @"..\x")] }));
        Assert.NotEmpty(DeploymentStoreRules.ValidateProfiles(new(2, 0, [])));
    }

    [Fact]
    public void ProfileRevisionsFollowContentChanges()
    {
        var kept = Profile("유지");
        var edited = Profile("수정");
        var stored = new DeployProfilesDocument(1, 7, [kept with { Revision = 3 }, edited with { Revision = 5 }]);
        var added = Profile("추가");
        var next = new DeployProfilesDocument(1, 0, [kept with { Revision = 99 }, edited with { FileFilter = "*.dll" }, added]);
        var prepared = DeploymentStoreRules.PrepareForSave(stored, next);
        Assert.Equal(8, prepared.Revision);
        Assert.Equal(new long[] { 3, 6, 1 }, prepared.Profiles.Select(p => p.Revision).ToArray());
        Assert.Equal(1, DeploymentStoreRules.PrepareForSave(null, next).Revision);
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData(@".\deploy")]
    [InlineData(@"LAB\deploy")]
    [InlineData("deploy@lab.local")]
    public void AccountUserNameFormsAreAccepted(string userName) =>
        Assert.Empty(Check(new DeployAccount(Guid.NewGuid(), "시험장", userName, FakeBlob), new DeployAccount(Guid.NewGuid(), "암호 없음", userName, null)));

    [Theory]
    [InlineData("")]
    [InlineData(@"a\b\c")]
    [InlineData(@"\user")]
    [InlineData(@"LAB\")]
    [InlineData("@lab")]
    [InlineData(" user")]
    public void BadUserNamesAreRejected(string userName) => Assert.NotEmpty(Check(new DeployAccount(Guid.NewGuid(), "a", userName, null)));

    [Theory]
    [InlineData("Passw0rd")]          // valid Base64, but not a DPAPI blob
    [InlineData("hunter2")]
    [InlineData("")]
    public void PlainTextIsNeverAcceptedAsAProtectedPassword(string value)
    {
        Assert.False(DeploymentStoreRules.IsDpapiBlob(value));
        Assert.NotEmpty(Check(new DeployAccount(Guid.NewGuid(), "a", "user", value)));
    }

    [Fact]
    public void AccountLabelsAndIdsAreUnique()
    {
        var a = new DeployAccount(Guid.NewGuid(), "시험장", "user", null);
        Assert.NotEmpty(Check(a, a with { Id = Guid.NewGuid(), Label = "시험장" }));
        Assert.NotEmpty(Check(a, a with { Label = "다른" }));
    }

    [Fact]
    public void PlainSecretFieldsAreFoundByNameOnly()
    {
        using var json = JsonDocument.Parse("""
            {"schemaVersion":1,"accounts":[{"label":"lab","userName":"u","protectedPassword":null,"password":"hunter2","Pwd":"x"},{"label":"ok","userName":"v"}]}
            """);
        var found = DeploymentStoreRules.FindPlainSecretFields(json.RootElement);
        Assert.Equal(new[] { "lab.password", "lab.Pwd" }, found.ToArray());
        Assert.DoesNotContain(found, f => f.Contains("hunter2"));
    }

    [Fact]
    public void RunRecordsKeepRelativePathsOnly()
    {
        DeployRunRecord Run(string path) => new(1, Guid.NewGuid(), Guid.NewGuid(), 3, "p", DateTimeOffset.UtcNow, null,
            [new(Guid.NewGuid(), "pc", @"deploy\app", DeployRunTargetOutcome.Succeeded, 1, 0, 0, 10, [new(path, DeployItemStatus.Copied)])]);
        Assert.Empty(DeploymentStoreRules.ValidateRun(Run(@"bin\a.dll")));
        Assert.NotEmpty(DeploymentStoreRules.ValidateRun(Run(@"D:\work\bin\a.dll")));
        Assert.NotEmpty(DeploymentStoreRules.ValidateRun(Run(@"\\pc\deploy\a.dll")));
        Assert.NotEmpty(DeploymentStoreRules.ValidateRun(Run(@"..\a.dll")));
    }
}
