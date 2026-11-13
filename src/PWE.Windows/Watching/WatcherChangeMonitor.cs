using PWE.Core.Abstractions;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Enumeration;

namespace PWE.Windows.Watching;

public sealed class WatcherChangeMonitor : IChangeMonitor
{
    private static readonly SemaphoreSlim LocalStarts=new(2,2), RemoteStarts=new(1,1);
    private readonly object gate=new();
    private readonly Dictionary<string,WatchEntry> watches=new(StringComparer.OrdinalIgnoreCase);
    private readonly PathTypeClassifier classifier;
    private readonly Action<string>? beforeStart;
    private volatile bool disposed;
    public WatcherChangeMonitor(PathTypeClassifier? classifier=null, Action<string>? beforeStart=null) { this.classifier=classifier ?? new(); this.beforeStart=beforeStart; }
    public IWatchLease Watch(WatchRequest request, Action<DirectoryInvalidation> onInvalidated)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(onInvalidated);
        if (!Path.IsPathFullyQualified(request.AbsolutePath)) throw new ArgumentException("A fully qualified path is required.");
        var path=Path.TrimEndingDirectorySeparator(request.AbsolutePath); var lease=new Lease(this,request,onInvalidated);
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if (!watches.TryGetValue(path,out var entry))
            {
                entry=new WatchEntry(this,path); watches.Add(path,entry); entry.Leases.Add(lease); lease.Watch=entry;
                _=Task.Run(entry.StartAsync);
            }
            else { entry.Leases.Add(lease); lease.Watch=entry; }
        }
        return lease;
    }
    private void Remove(Lease lease)
    {
        WatchEntry? stop=null;
        lease.Deactivate();
        lock(gate)
        {
            if (lease.Watch is not { } entry) return;
            entry.Leases.Remove(lease); lease.Watch=null;
            if (entry.Leases.Count==0) { watches.Remove(entry.Path); entry.Stopped=true; stop=entry; }
        }
        stop?.DisposeResources();
    }
    public void Dispose()
    {
        WatchEntry[] entries; Lease[] leases;
        lock(gate)
        {
            if(disposed) return; disposed=true; entries=watches.Values.ToArray(); watches.Clear();
            foreach(var entry in entries) entry.Stopped=true;
            leases=entries.SelectMany(entry=>entry.Leases).ToArray();
        }
        foreach(var lease in leases) lease.Deactivate();
        foreach(var entry in entries) entry.DisposeResources();
    }
    private sealed class Lease(WatcherChangeMonitor owner, WatchRequest request, Action<DirectoryInvalidation> callback) : IWatchLease
    {
        private readonly object callbackGate=new(); private bool active=true;
        public Guid Id { get; }=Guid.NewGuid(); public WatchEntry? Watch;
        public void Dispose()=>owner.Remove(this);
        public void Deactivate() { lock(callbackGate) active=false; }
        public void Notify(ChangeReason reason,AppError? error=null) { lock(callbackGate) { if(active && !owner.disposed) callback(new(request.Location,Id,request.Epoch,reason,error)); } }
    }
    private sealed class WatchEntry(WatcherChangeMonitor owner,string path)
    {
        public string Path { get; }=path; public List<Lease> Leases { get; }=[]; public bool Stopped; public bool? Remote;
        private FileSystemWatcher? watcher; private Timer? timer; private DateTime first; private ChangeReason pending; private AppError? pendingError;
        public async Task StartAsync()
        {
            try
            {
                var remote=await owner.classifier.IsRemoteAsync(Path).ConfigureAwait(false);
                lock(owner.gate)
                {
                    if(Stopped || owner.disposed) return;
                    if(owner.watches.Values.Count(x=>x.Remote==remote)>=(remote ? 1 : 16)) { Signal(ChangeReason.Unavailable,new(ErrorCode.WatcherUnavailable,"Watch capacity reached.")); return; }
                    Remote=remote;
                }
                var slots=remote ? RemoteStarts : LocalStarts;
                await slots.WaitAsync().ConfigureAwait(false);
                try
                {
                    lock(owner.gate) if(Stopped || owner.disposed) return;
                    // Slots remain held until every synchronous start operation returns.
                    owner.beforeStart?.Invoke(Path);
                    lock(owner.gate) if(Stopped || owner.disposed) return;
                    var fsw=new FileSystemWatcher(Path) { IncludeSubdirectories=false, NotifyFilter=NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Attributes | NotifyFilters.Size };
                    try
                    {
                        fsw.Changed+=(_,_)=>Signal(ChangeReason.Changed); fsw.Created+=(_,_)=>Signal(ChangeReason.Changed); fsw.Deleted+=(_,_)=>Signal(ChangeReason.Deleted); fsw.Renamed+=(_,_)=>Signal(ChangeReason.Renamed);
                        fsw.Error+=(_,e)=>Signal(e.GetException() is InternalBufferOverflowException ? ChangeReason.Overflow : ChangeReason.Unavailable,new(ErrorCode.WatcherUnavailable,e.GetException().Message));
                        fsw.EnableRaisingEvents=true;
                        lock(owner.gate) { if(!Stopped && !owner.disposed) { watcher=fsw; fsw=null!; } }
                    }
                    finally { fsw?.Dispose(); }
                }
                finally { slots.Release(); }
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            { Signal(ChangeReason.Unavailable,new(ErrorCode.WatcherUnavailable,e.Message,HResult:e.HResult)); }
        }
        private void Signal(ChangeReason reason,AppError? error=null)
        {
            lock(owner.gate)
            {
                if(Stopped) return; var now=DateTime.UtcNow;
                if(timer is null) { first=now; pending=reason; pendingError=error; timer=new Timer(_=>Flush(),null,Timeout.Infinite,Timeout.Infinite); }
                else if(reason is ChangeReason.Overflow or ChangeReason.Unavailable || pending is not (ChangeReason.Overflow or ChangeReason.Unavailable)) { pending=reason; pendingError=error; }
                timer.Change(TimeSpan.FromMilliseconds(Math.Max(0,Math.Min(250,(first.AddSeconds(2)-now).TotalMilliseconds))),Timeout.InfiniteTimeSpan);
            }
        }
        private void Flush()
        {
            Lease[] targets; ChangeReason reason; AppError? error; Timer? oldTimer;
            lock(owner.gate) { if(Stopped || timer is null) return; oldTimer=timer; timer=null; targets=Leases.ToArray(); reason=pending; error=pendingError; }
            oldTimer.Dispose(); foreach(var lease in targets) lease.Notify(reason,error);
        }
        public void DisposeResources()
        {
            FileSystemWatcher? old; Timer? oldTimer;
            lock(owner.gate) { old=watcher; watcher=null; oldTimer=timer; timer=null; }
            oldTimer?.Dispose(); old?.Dispose();
        }
    }
}
