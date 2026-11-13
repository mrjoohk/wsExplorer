using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

[assembly: InternalsVisibleTo("PWE.Windows.Tests")]
namespace PWE.Windows.FileSystem.Identity;

public sealed class WindowsPathProbe(IPathRules rules) : IProjectPathProbe
{
    private static readonly SemaphoreSlim LocalSlots = new(2, 2);
    private static readonly SemaphoreSlim RemoteSlots = new(1, 1);
    private readonly PWE.Windows.FileSystem.Enumeration.PathTypeClassifier classifier = new();
    private const uint ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out uint info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string file, StringBuilder volume, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, StringBuilder? label, uint labelLength, out uint serial,
        out uint maximumComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemLength);
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    public async Task<PathProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        bool remote = await classifier.IsRemoteAsync(path, cancellationToken).ConfigureAwait(false);
        var slots = remote ? RemoteSlots : LocalSlots;
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        // Cancellation cannot interrupt synchronous OS calls. Retain the slot until all native work ends.
        return await Task.Run(() =>
        {
            try { cancellationToken.ThrowIfCancellationRequested(); return Probe(path); }
            finally { slots.Release(); }
        }).ConfigureAwait(false);
    }
    private PathProbeResult Probe(string path)
    {
        var normalized = rules.NormalizeAbsolute(path);
        if (!normalized.IsSuccess) return new(path, false, false, false, Error: normalized.Error);
        var name = normalized.Value!;
        using var handle = CreateFileW(name, 0, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            var code = error switch { 2 or 3 => ErrorCode.NotFound, 5 => ErrorCode.AccessDenied, 53 or 67 => ErrorCode.Offline, _ => ErrorCode.Unknown };
            return new(name, false, false, false, Error: NativeError("CreateFileW", error, code));
        }
        if (!GetFileInformationByHandle(handle, out var info)) return Failure(name, "GetFileInformationByHandle", Marshal.GetLastWin32Error());
        bool directory = (info.Attributes & 0x10) != 0, reparse = (info.Attributes & 0x400) != 0;
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0) return Failure(name, "GetFinalPathNameByHandleW", Marshal.GetLastWin32Error());
        if (length >= buffer.Capacity) return Failure(name, "GetFinalPathNameByHandleW(buffer)", 122);
        var final = buffer.ToString();
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) final = @"\\" + final[8..];
        else if (final.StartsWith(@"\\?\")) final = final[4..];
        var finalNormalized = rules.NormalizeAbsolute(final);
        if (!finalNormalized.IsSuccess) return new(name, true, directory, reparse, Error: finalNormalized.Error);
        bool sensitive = false;
        if (directory)
        {
            if (GetFileInformationByHandleEx(handle, 23, out var flags, sizeof(uint))) sensitive = (flags & 1) != 0;
            else
            {
                int queryError = Marshal.GetLastWin32Error();
                // Only unsupported-class errors may use explicit FAT-family volume evidence.
                // Microsoft GetVolumeInformationW: FILE_CASE_SENSITIVE_SEARCH means support for case-sensitive names.
                // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-getvolumeinformationw
                // Microsoft exFAT specification §7.2 defines its case-insensitive, case-preserving names.
                // https://learn.microsoft.com/windows/win32/fileio/exfat-specification
                if (queryError is not (1 or 50 or 87)) return Failure(name, "GetFileInformationByHandleEx(FileCaseSensitiveInfo)", queryError);
                var volume = new StringBuilder(32768);
                if (!GetVolumePathNameW(finalNormalized.Value!, volume, (uint)volume.Capacity))
                    return Failure(name, "GetVolumePathNameW after FileCaseSensitiveInfo", Marshal.GetLastWin32Error());
                var fs = new StringBuilder(261);
                if (!GetVolumeInformationW(volume.ToString(), null, 0, out var serial, out _, out var volumeFlags, fs, (uint)fs.Capacity))
                    return Failure(name, "GetVolumeInformationW after FileCaseSensitiveInfo", Marshal.GetLastWin32Error());
                if (serial != info.VolumeSerial || !SupportsCaseInsensitiveFallback(queryError, fs.ToString(), volumeFlags))
                    return Failure(name, $"GetFileInformationByHandleEx(FileCaseSensitiveInfo); filesystem={fs}; flags=0x{volumeFlags:X8}; volumeIdentityMatch={serial == info.VolumeSerial}", queryError);
            }
        }
        var identity = $"{info.VolumeSerial:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
        return new(name, true, directory, reparse, finalNormalized.Value, identity, sensitive);
    }
    internal static bool SupportsCaseInsensitiveFallback(int error, string fileSystem, uint flags) =>
        error is 1 or 50 or 87 && (flags & 1) == 0 &&
        (fileSystem.Equals("exFAT", StringComparison.OrdinalIgnoreCase) || fileSystem.Equals("FAT", StringComparison.OrdinalIgnoreCase) || fileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase));
    private static AppError NativeError(string operation, int error, ErrorCode code = ErrorCode.Unknown) =>
        new(code, $"{operation} failed (Win32 {error}): {new Win32Exception(error).Message}", HResult: unchecked((int)(0x80070000u | (uint)error)));
    private static PathProbeResult Failure(string name, string operation, int error) => new(name, true, false, false, Error: NativeError(operation, error));
}
