using System.Text.Json;
using PWE.Core.Application.Paths;
using PWE.Core.Application.StateValidation;
using PWE.Core.Domain;
using PWE.Windows.Persistence.Atomic;
using PWE.Windows.Persistence.Configuration;
using Xunit;

namespace PWE.Windows.Tests.Configuration;

public sealed class JsonStateStoreTests
{
    private static string Root() => Path.Combine(Path.GetTempPath(), "pwe-state-" + Guid.NewGuid().ToString("N"));
    private static JsonStateStore<WorkspaceDocument> Store(string root) => new(root, "workspace.json", new WorkspaceValidator(new WindowsPathRules()), new AtomicJsonPublisher());
    private static void Delete(string root) { if (Directory.Exists(root)) Directory.Delete(root, true); }
    [Fact]
    public async Task First_save_and_same_revision_external_edit_conflict()
    {
        var root = Root(); try
        {
            var store = Store(root); var loaded = (await store.LoadAsync(cancellationToken: TestContext.Current.CancellationToken)).Value!; Assert.Equal(StateReadState.Missing, loaded.ReadState);
            var saved = await store.SaveAsync(new WorkspaceDocument(), loaded.Version!, cancellationToken: TestContext.Current.CancellationToken); Assert.True(saved.IsSuccess);
            var path = Path.Combine(root, "workspace.json"); var json = await File.ReadAllTextAsync(path, cancellationToken: TestContext.Current.CancellationToken); await File.WriteAllTextAsync(path, json + " ", cancellationToken: TestContext.Current.CancellationToken);
            var conflict = await store.SaveAsync(new WorkspaceDocument(), saved.Value!.Version, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(conflict.IsSuccess); Assert.Equal(ErrorCode.Conflict, conflict.Error!.Code); Assert.Equal(json + " ", await File.ReadAllTextAsync(path, cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { Delete(root); }
    }
    [Theory]
    [InlineData("{\"schemaVersion\":2}", StateReadState.UnsupportedSchema)]
    [InlineData("{\"schemaVersion\":1,\"schemaVersion\":1}", StateReadState.NeedsRecovery)]
    public async Task Unsupported_or_duplicate_input_cannot_be_overwritten(string json, StateReadState expected)
    {
        var root = Root(); Directory.CreateDirectory(root); try
        {
            var path = Path.Combine(root, "workspace.json"); await File.WriteAllTextAsync(path, json, cancellationToken: TestContext.Current.CancellationToken); var store = Store(root);
            Assert.Equal(expected, (await store.LoadAsync(cancellationToken: TestContext.Current.CancellationToken)).Value!.ReadState);
            Assert.False((await store.SaveAsync(new WorkspaceDocument(), StateVersion.Missing, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.Equal(json, await File.ReadAllTextAsync(path, cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { Delete(root); }
    }
    [Fact]
    public async Task Backup_restore_requires_explicit_current_fingerprint()
    {
        var root = Root(); try
        {
            var store = Store(root); var a = await store.SaveAsync(new WorkspaceDocument(), StateVersion.Missing, cancellationToken: TestContext.Current.CancellationToken); Assert.True(a.IsSuccess);
            var loaded = (await store.LoadAsync(cancellationToken: TestContext.Current.CancellationToken)).Value!; var b = await store.SaveAsync(loaded.Value! with { Workspace = loaded.Value!.Workspace with { Name = "new" } }, loaded.Version!, cancellationToken: TestContext.Current.CancellationToken); Assert.True(b.IsSuccess);
            await File.WriteAllTextAsync(Path.Combine(root, "workspace.json"), "broken", cancellationToken: TestContext.Current.CancellationToken);
            var corrupt = (await store.LoadAsync(cancellationToken: TestContext.Current.CancellationToken)).Value!; Assert.Equal(StateReadState.NeedsRecovery, corrupt.ReadState); var candidate = Assert.Single(corrupt.RecoveryCandidates);
            Assert.False((await store.RestoreAsync(new(candidate.Id, "stale"), cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await store.RestoreAsync(new(candidate.Id, corrupt.Version!.ContentSha256), cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(root, "recovery"), "*.original"));
        }
        finally { Delete(root); }
    }
    [Fact]
    public async Task Unknown_fields_roundtrip_and_leftover_temp_is_quarantined()
    {
        var root = Root(); Directory.CreateDirectory(root); try
        {
            var doc = new WorkspaceDocument { Extensions = new() { ["futureField"] = JsonSerializer.SerializeToElement(new { x = 42 }) } };
            var store = Store(root); Assert.True((await store.SaveAsync(doc, StateVersion.Missing, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            await File.WriteAllTextAsync(Path.Combine(root, "workspace.json.stale.tmp"), "partial", cancellationToken: TestContext.Current.CancellationToken);
            var loaded = (await store.LoadAsync(cancellationToken: TestContext.Current.CancellationToken)).Value!; Assert.Equal(42, loaded.Value!.Extensions!["futureField"].GetProperty("x").GetInt32());
            Assert.True((await store.SaveAsync(loaded.Value, loaded.Version!, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery"), "*.tmp.*"));
            Assert.Contains("futureField", await File.ReadAllTextAsync(Path.Combine(root, "workspace.json"), cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { Delete(root); }
    }
    [Fact]
    public async Task Invalid_ui_fields_load_then_sanitize()
    {
        var root = Root(); Directory.CreateDirectory(root); try
        {
            var workspace = new WorkspaceDocument(); var state = new UiStateDocument { WorkspaceId = workspace.Workspace.Id, SelectedRelativePath = "..\\escape", Layout = new UiLayout { LeftPanelWidthDip = 900, SortColumn = "bad" } };
            await File.WriteAllBytesAsync(Path.Combine(root, "ui-state.json"), JsonSerializer.SerializeToUtf8Bytes(state, StateJson.Options), cancellationToken: TestContext.Current.CancellationToken);
            var rules = new WindowsPathRules(); var store = new JsonStateStore<UiStateDocument>(root, "ui-state.json", new UiStateValidator(rules), new AtomicJsonPublisher());
            var loaded = (await store.LoadAsync(cancellationToken: TestContext.Current.CancellationToken)).Value!; Assert.Equal(StateReadState.Loaded, loaded.ReadState);
            var fixedState = new UiStateSanitizer(rules).Sanitize(workspace, loaded.Value!);
            Assert.Equal("", fixedState.SelectedRelativePath); Assert.Equal(600, fixedState.Layout.LeftPanelWidthDip); Assert.Equal("name", fixedState.Layout.SortColumn);
            Assert.True((await store.SaveAsync(fixedState, loaded.Version!, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
        }
        finally { Delete(root); }
    }
}
