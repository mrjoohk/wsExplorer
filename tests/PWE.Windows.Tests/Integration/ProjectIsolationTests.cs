using System.Diagnostics;
using System.Security.Cryptography;
using PWE.Core.Application.Paths;
using PWE.Core.Application.Projects;
using PWE.Core.Application.StateValidation;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Identity;
using PWE.Windows.Persistence.Atomic;
using PWE.Windows.Persistence.Configuration;

namespace PWE.Windows.Tests.Integration;

public class ProjectIsolationTests
{
    [Fact]
    public async Task RegistrationAliasAndUnregisterPreserveTrackedAndUntrackedGitState()
    {
        var token=TestContext.Current.CancellationToken;
        string fixtureName="PWE-GitFixture-"+Guid.NewGuid().ToString("N");
        string root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),fixtureName));
        string project=Path.Combine(root,"project"), data=Path.Combine(root,"state");
        Directory.CreateDirectory(project);
        try
        {
            await Git(project,token,"-c","init.templateDir=","init","--quiet");
            await File.WriteAllTextAsync(Path.Combine(project,"README.md"),"tracked original",token);
            string hash=(await Git(project,token,"hash-object","-w","--no-filters","README.md")).Trim();
            await Git(project,token,"update-index","--add","--cacheinfo","100644,"+hash+",README.md");
            await File.WriteAllTextAsync(Path.Combine(project,"README.md"),"tracked modification",token);
            await File.WriteAllTextAsync(Path.Combine(project,"notes.txt"),"untracked file",token);
            string before=await Git(project,token,"status","--porcelain=v1","--untracked-files=all");
            var beforeTree=Manifest(project);
            var rules=new WindowsPathRules();
            var store=new JsonStateStore<WorkspaceDocument>(data,"workspace.json",new WorkspaceValidator(rules),new AtomicJsonPublisher());
            var registry=new ProjectRegistry(store,rules,new WindowsPathProbe(rules),data);
            Assert.True((await registry.LoadAsync(token)).IsSuccess);
            var added=await registry.RegisterAsync(new(project,"Fixture"),token);
            Assert.True(added.IsSuccess,added.Error?.UserMessage);
            Assert.True((await registry.UpdateAsync(new(added.Value!.Id,DisplayName:"Changed alias"),token)).IsSuccess);
            Assert.True((await registry.UnregisterAsync(added.Value.Id,token)).IsSuccess);
            Assert.Equal(before,await Git(project,token,"status","--porcelain=v1","--untracked-files=all"));
            Assert.Equal(beforeTree,Manifest(project));
            Assert.True(File.Exists(Path.Combine(data,"workspace.json")));
            Assert.Empty(registry.Current!.Projects);
        }
        finally
        {
            CleanFixture(root, fixtureName);
        }
    }
    private static void CleanFixture(string root, string fixtureName)
    {
        var temp=Path.GetFullPath(Path.GetTempPath()); var expected=Path.GetFullPath(Path.Combine(temp,fixtureName));
        Assert.True(fixtureName.StartsWith("PWE-GitFixture-",StringComparison.Ordinal) && Guid.TryParseExact(fixtureName["PWE-GitFixture-".Length..],"N",out _));
        Assert.Equal(expected,Path.GetFullPath(root),ignoreCase:true);
        Assert.Equal(temp.TrimEnd(Path.DirectorySeparatorChar),Path.GetDirectoryName(expected),ignoreCase:true);
        if (!Directory.Exists(expected)) return;
        var files=new List<string>(); var pending=new Stack<string>(); pending.Push(expected);
        while (pending.TryPop(out var directory))
        {
            Assert.False((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                Assert.StartsWith(expected + Path.DirectorySeparatorChar,Path.GetFullPath(entry),StringComparison.OrdinalIgnoreCase);
                var attributes=File.GetAttributes(entry); Assert.False((attributes & FileAttributes.ReparsePoint) != 0);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry); else files.Add(entry);
            }
        }
        foreach (var file in files) File.SetAttributes(file,File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        Directory.Delete(expected,true);
    }
    private static string[] Manifest(string root) => Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)
        .Where(x=>!Path.GetRelativePath(root,x).StartsWith(".git"+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
        .Select(x=>Path.GetRelativePath(root,x)+":"+Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(x)))).Order().ToArray();
    private static async Task<string> Git(string directory,CancellationToken token,params string[] arguments)
    {
        var start=new ProcessStartInfo("git") { UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
        start.Environment["GIT_OPTIONAL_LOCKS"]="0";
        start.ArgumentList.Add("-C");start.ArgumentList.Add(directory);
        foreach(var argument in arguments)start.ArgumentList.Add(argument);
        using var process=Process.Start(start)!;
        string output=await process.StandardOutput.ReadToEndAsync(token);
        string error=await process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        Assert.True(process.ExitCode==0,error);
        return output;
    }
}
