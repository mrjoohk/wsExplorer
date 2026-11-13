namespace PWE.Windows.FileSystem.Enumeration;

/// <summary>Bounds potentially blocking mapped-drive classification per drive letter.</summary>
public sealed class PathTypeClassifier
{
    private static readonly SemaphoreSlim[] DriveSlots = Enumerable.Range(0,26).Select(_ => new SemaphoreSlim(1,1)).ToArray();
    private readonly Func<string,bool> classify;
    public PathTypeClassifier(Func<string,bool>? classify = null) => this.classify=classify ?? DirectoryReader.IsRemote;
    public async Task<bool> IsRemoteAsync(string path, CancellationToken cancellationToken = default)
    {
        if (path.StartsWith(@"\\")) return true;
        if (path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0])) return true;
        var slot=DriveSlots[char.ToUpperInvariant(path[0])-'A'];
        await slot.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Cancellation cannot release this slot while DriveInfo is still blocked.
            var result=await Task.Run(() => classify(path), CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally { slot.Release(); }
    }
}
