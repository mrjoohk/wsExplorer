using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PWE.Core.Domain;

namespace PWE.Windows.Diagnostics;

/// <summary>Bounded local diagnostics. File names, paths and exception text are deliberately excluded.</summary>
public sealed class DiagnosticLog : IDisposable
{
    private readonly string directory;
    private readonly long maxBytes;
    private readonly int fileCount;
    private readonly Channel<string> queue = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { SingleReader=true,FullMode=BoundedChannelFullMode.DropOldest });
    private readonly Task writer;
    public bool IsAvailable { get; private set; } = true;
    public DiagnosticLog(string root, long maxBytes=10*1024*1024, int fileCount=5)
    {
        directory=Path.Combine(Path.GetFullPath(root),"logs");
        this.maxBytes=Math.Max(256,maxBytes);this.fileCount=Math.Clamp(fileCount,1,20);
        writer=Task.Run(WriteLoopAsync);
    }
    public void Write(string eventId,AppError? error=null,Guid? operationId=null)
    {
        queue.Writer.TryWrite(JsonSerializer.Serialize(new { atUtc=DateTimeOffset.UtcNow,eventId,code=error?.Code.ToString(),hresult=error?.HResult,operationId }));
    }
    private async Task WriteLoopAsync()
    {
        await foreach(var line in queue.Reader.ReadAllAsync())
        {
            try
            {
                Directory.CreateDirectory(directory);
                string path=Path.Combine(directory,"diagnostics.jsonl");
                if(File.Exists(path) && new FileInfo(path).Length+Encoding.UTF8.GetByteCount(line)+1>maxBytes)
                {
                    if(fileCount==1) File.Delete(path);
                    else
                    {
                        for(int i=fileCount-1;i>=1;i--)
                        {
                            string target=Path.Combine(directory,$"diagnostics.{i}.jsonl");
                            string source=i==1 ? path : Path.Combine(directory,$"diagnostics.{i-1}.jsonl");
                            if(File.Exists(target))File.Delete(target);
                            if(File.Exists(source))File.Move(source,target);
                        }
                    }
                }
                await File.AppendAllTextAsync(path,line+"\n",new UTF8Encoding(false));
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) { IsAvailable=false; }
        }
    }
    // Disposal keeps application shutdown bounded; callers inspecting/deleting
    // the log directory can explicitly wait for the writer to release its files.
    public Task DrainAsync() => writer;
    public void Dispose() { queue.Writer.TryComplete(); writer.Wait(TimeSpan.FromSeconds(2)); }
}
