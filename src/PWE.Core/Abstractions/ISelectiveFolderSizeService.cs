using PWE.Core.Domain;

namespace PWE.Core.Abstractions;

public interface ISelectiveFolderSizeService
{
    // These RAM-only calls never traverse the filesystem or block on the index.
    FolderSizeScopeStatus? GetScope(ProjectRegistration project, string relativePath);
    FolderSizeScopeStatus RequestScope(ProjectRegistration project, string relativePath);
    void CancelScope(ProjectRegistration project, string relativePath);
    event Action<FolderSizeScopeStatus>? ScopeChanged;

    // childName is empty (the selected folder) or one immediate child name.
    // Results remain hidden until the entire selected-folder scan has finished.
    Task<FolderSizeScopeView?> GetScopeViewAsync(ProjectRegistration project,
        string relativePath, string childName, CancellationToken cancellationToken = default);
}
