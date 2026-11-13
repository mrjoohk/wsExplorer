using PWE.Core.Domain;
using PWE.Windows.Diagnostics;

namespace PWE.Windows.Tests.Diagnostics;

public class DiagnosticLogTests
{
    [Fact]
    public async Task DiagnosticsExcludeSensitiveMessageAndKeepRotationBounded()
    {
        string root=Path.Combine(Path.GetTempPath(),"PWE-Diagnostics-"+Guid.NewGuid().ToString("N"));
        var log=new DiagnosticLog(root,512,2);
        try
        {
            for(int i=0;i<30;i++)log.Write("fixture.error",new(ErrorCode.AccessDenied,@"C:\sensitive\private.txt"));
            log.Dispose();
            await log.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10),TestContext.Current.CancellationToken);
            var files=Directory.GetFiles(Path.Combine(root,"logs"));
            Assert.InRange(files.Length,1,2);
            foreach(var file in files)
            {
                string contents=File.ReadAllText(file);
                Assert.DoesNotContain("sensitive",contents);
                Assert.DoesNotContain("private.txt",contents);
                Assert.Contains("AccessDenied",contents);
            }
        }
        finally
        {
            log.Dispose();
            await log.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10),TestContext.Current.CancellationToken);
            Assert.StartsWith(Path.Combine(Path.GetTempPath(),"PWE-Diagnostics-"),root,StringComparison.OrdinalIgnoreCase);
            if(Directory.Exists(root))Directory.Delete(root,true);
        }
    }
}
