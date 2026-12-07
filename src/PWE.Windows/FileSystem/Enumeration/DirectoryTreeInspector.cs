using System.IO.Enumeration;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Enumeration;

/// <summary>
/// Checks a folder before it is copied. The Windows copy engine follows junctions and symbolic links, so a link inside the
/// subtree could pull in content from outside the project; a folder whose names differ only by case cannot be copied to a
/// case-insensitive destination without losing files. Any such entry, an unreadable folder or a subtree larger than the
/// entry limit rejects the copy before anything is written.
/// </summary>
public sealed class DirectoryTreeInspector(int entryLimit = DirectoryTreeInspector.DefaultEntryLimit) : IDirectoryTreeInspector
{
    public const int DefaultEntryLimit = 100_000;
    private const FileAttributes Reparse = FileAttributes.ReparsePoint;

    public Task<Result<DirectoryTreeSummary>> InspectAsync(string directory, CancellationToken cancellationToken = default) =>
        Task.Run(() => Inspect(directory, cancellationToken), cancellationToken);

    private Result<DirectoryTreeSummary> Inspect(string root, CancellationToken ct)
    {
        int files = 0, folders = 0; long bytes = 0;
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var folder = pending.Dequeue();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var listing = new FileSystemEnumerable<(string Name, string Path, bool IsDirectory, FileAttributes Attributes, long Length)>(folder,
                    (ref FileSystemEntry e) => (e.FileName.ToString(), e.ToFullPath(), e.IsDirectory, e.Attributes, e.IsDirectory ? 0 : e.Length),
                    new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false });
                foreach (var entry in listing)
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = Relative(root, entry.Path);
                    if ((entry.Attributes & Reparse) != 0)
                        return Fail(ErrorCode.UnsupportedReparse, $"폴더 안에 링크(정션·심볼릭 링크·클라우드 자리 표시자)가 있어 복사하지 않았습니다: {relative}");
                    if (!names.Add(entry.Name))
                        return Fail(ErrorCode.Conflict, $"대소문자만 다른 이름이 함께 있어 복사하지 않았습니다: {relative}");
                    if (entry.IsDirectory) { folders++; pending.Enqueue(entry.Path); }
                    else { files++; bytes += entry.Length; }
                    if (files + folders > entryLimit)
                        return Fail(ErrorCode.Conflict, $"폴더 안 항목이 {entryLimit:N0}개를 넘어 복사하지 않았습니다. Windows 탐색기에서 복사하세요.");
                }
            }
            catch (UnauthorizedAccessException)
            { return Fail(ErrorCode.AccessDenied, $"읽을 수 없는 하위 폴더가 있어 복사하지 않았습니다: {Relative(root, folder)}"); }
            catch (DirectoryNotFoundException)
            { return Fail(ErrorCode.NotFound, $"복사하려던 폴더가 바뀌었습니다: {Relative(root, folder)}"); }
            catch (IOException error)
            { return Fail(ErrorCode.Unknown, $"하위 폴더를 확인하지 못했습니다: {Relative(root, folder)} ({error.Message})", error.HResult); }
        }
        return Result<DirectoryTreeSummary>.Success(new(files, folders, bytes));
    }

    private static string Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var name = Path.GetFileName(root.TrimEnd('\\'));
        return relative == "." ? name : Path.Combine(name, relative);
    }

    private static Result<DirectoryTreeSummary> Fail(ErrorCode code, string message, int? hresult = null) =>
        Result<DirectoryTreeSummary>.Failure(new(code, message, HResult: hresult));
}
