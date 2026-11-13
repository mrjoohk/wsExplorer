using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Windows.Shell.Clipboard;

/// <summary>Construct and call on the UI STA. External Cut reception is intentionally unsupported.</summary>
public sealed class ClipboardBridge : IClipboardBridge
{
    private const string DropEffect = "Preferred DropEffect";
    private const string SessionFormat = "PWE.Clipboard.Session.v1";
    private readonly Dispatcher dispatcher;
    private DataObject? ownedObject; // Keep the original data object alive on its originating UI STA.
    private ClipboardFiles? owned;
    private uint sequence;

    public ClipboardBridge()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) throw new InvalidOperationException("ClipboardBridge requires the UI STA.");
        dispatcher = Dispatcher.CurrentDispatcher;
    }

    public Result<Unit> SetFiles(IReadOnlyList<FileItemRef> files, bool move)
    {
        VerifyAccess();
        if (files.Count == 0 || files.Any(x => !Valid(x.AbsolutePath))) return Fail<Unit>(ErrorCode.InvalidPath, "Clipboard files must have fully qualified paths.");
        try
        {
            var snapshot = Array.AsReadOnly(files.ToArray());
            var session = Guid.NewGuid();
            var paths = new StringCollection();
            paths.AddRange(snapshot.Select(x => x.AbsolutePath).ToArray());
            var data = new DataObject();
            data.SetFileDropList(paths);
            data.SetData(DropEffect, new MemoryStream(BitConverter.GetBytes(move ? 2u : 1u), false));
            data.SetData(SessionFormat, session.ToString("D"));
            System.Windows.Clipboard.SetDataObject(data, false);
            ownedObject = data;
            owned = new(snapshot, move, session, true);
            sequence = GetClipboardSequenceNumber();
            return Result<Unit>.Success(Unit.Value);
        }
        catch (ExternalException error) { return ClipboardFailure<Unit>(error); }
    }

    public Result<ClipboardFiles> ReadFiles()
    {
        VerifyAccess();
        try
        {
            var data = System.Windows.Clipboard.GetDataObject();
            if (data is null || !data.GetDataPresent(DataFormats.FileDrop, false)) return Fail<ClipboardFiles>(ErrorCode.UnsupportedPath, "The clipboard does not contain filesystem files.");
            if (IsCurrentOwned(data)) return Result<ClipboardFiles>.Success(owned!);
            if (data.GetData(DataFormats.FileDrop, false) is not string[] paths || paths.Length == 0 || paths.Any(x => !Valid(x)))
                return Fail<ClipboardFiles>(ErrorCode.UnsupportedPath, "Virtual items and text paths are not supported.");
            uint effect = ReadEffect(data.GetData(DropEffect, false));
            if ((effect & 2u) != 0) return Fail<ClipboardFiles>(ErrorCode.UnsupportedPath, "External Cut is disabled until Explorer completion interoperability is validated. Use Copy.");
            if (effect != 0 && effect != 1) return Fail<ClipboardFiles>(ErrorCode.UnsupportedPath, "Unsupported clipboard drop effect.");
            var files = paths.Select(path => new FileItemRef(path, (File.GetAttributes(path) & FileAttributes.Directory) != 0)).ToArray();
            return Result<ClipboardFiles>.Success(new(Array.AsReadOnly(files), false, Guid.NewGuid(), false));
        }
        catch (Exception error) when (error is ExternalException or IOException or UnauthorizedAccessException)
        { return ClipboardFailure<ClipboardFiles>(error); }
    }

    public Result<Unit> CompletePaste(ClipboardFiles original, FileOperationResult result)
    {
        VerifyAccess();
        if (!original.IsMove || !original.OwnedByApplication) return Result<Unit>.Success(Unit.Value);
        try
        {
            var current = System.Windows.Clipboard.GetDataObject();
            if (owned is null || original.SessionId != owned.SessionId || !IsCurrentOwned(current)) return Result<Unit>.Success(Unit.Value);
            // Use our retained snapshot, never caller-supplied paths, when changing owned contents.
            if (result.ReconciliationRequired || result.OverallStatus is OperationStatus.Indeterminate or OperationStatus.Rejected)
                return Result<Unit>.Success(Unit.Value);
            var remaining = ClipboardCompletionPolicy.Remaining(owned.Items, result);
            if (remaining.Count == owned.Items.Count) return Result<Unit>.Success(Unit.Value);
            if (remaining.Count > 0) return SetFiles(remaining, true);
            // No native Performed DropEffect/Paste Succeeded claim is sent for partial batches.
            System.Windows.Clipboard.Clear();
            owned = null; ownedObject = null; sequence = 0;
            return Result<Unit>.Success(Unit.Value);
        }
        catch (ExternalException error) { return ClipboardFailure<Unit>(error); }
    }

    private bool IsCurrentOwned(System.Windows.IDataObject? data) => ownedObject is not null && owned is not null && sequence != 0 && sequence == GetClipboardSequenceNumber()
        && data?.GetData(SessionFormat, false) is string marker && marker == owned.SessionId.ToString("D");
    private void VerifyAccess() => dispatcher.VerifyAccess();
    private static bool Valid(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.Contains('\0');
    private static uint ReadEffect(object? value)
    {
        if (value is null) return 0; // Explorer Copy without a preference is a copy.
        if (value is byte[] bytes && bytes.Length == 4) return BitConverter.ToUInt32(bytes);
        if (value is MemoryStream stream && stream.Length == 4) return BitConverter.ToUInt32(stream.ToArray());
        // A malformed preference must not silently downgrade a possible move to copy.
        return uint.MaxValue;
    }
    private static Result<T> Fail<T>(ErrorCode code, string message) => Result<T>.Failure(new(code, message));
    private static Result<T> ClipboardFailure<T>(Exception error) => Result<T>.Failure(new(ErrorCode.Unknown, "The clipboard is unavailable or its files cannot be read.", true, error.HResult));
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
}

public static class ClipboardCompletionPolicy
{
    public static IReadOnlyList<FileItemRef> Remaining(IReadOnlyList<FileItemRef> original, FileOperationResult result)
    {
        if (result.ReconciliationRequired || result.OverallStatus is OperationStatus.Indeterminate or OperationStatus.Rejected) return original.ToArray();
        return original.Where(source =>
        {
            var matches = result.Items.Where(item => StringComparer.OrdinalIgnoreCase.Equals(item.SourcePath, source.AbsolutePath)).ToArray();
            return matches.Length != 1 || matches[0].Status != OperationItemStatus.Succeeded;
        }).ToArray();
    }
}
