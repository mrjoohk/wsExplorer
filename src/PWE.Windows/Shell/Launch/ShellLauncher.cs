using System.Runtime.InteropServices;
using PWE.Core.Abstractions;
using PWE.Core.Domain;
using PWE.Windows.Shell.Runtime;

namespace PWE.Windows.Shell.Launch;

public sealed class ShellLauncher(ShellStaRuntime runtime) : IShellLauncher
{
    public Result<Unit> Open(string absolutePath) => Run(absolutePath, () => Execute(absolutePath, "open", 0));
    public Result<Unit> ShowProperties(string absolutePath, nint ownerWindow = default) => Run(absolutePath, () => Execute(absolutePath, "properties", ownerWindow));
    public Result<Unit> ShowInExplorer(string absolutePath) => Run(absolutePath, () =>
    {
        int hr = SHParseDisplayName(absolutePath, 0, out var pidl, 0, out _);
        if (hr < 0) return Failure(hr);
        try { hr = SHOpenFolderAndSelectItems(pidl, 0, 0, 0); return hr < 0 ? Failure(hr) : Result<Unit>.Success(Unit.Value); }
        finally { Marshal.FreeCoTaskMem(pidl); }
    });

    private Result<Unit> Run(string path, Func<Result<Unit>> action)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path) || path.Contains('\0'))
            return Result<Unit>.Failure(new(ErrorCode.InvalidPath, "A fully qualified filesystem path is required."));
        try { return runtime.Invoke(action); }
        catch (COMException error) { return Failure(error.HResult); }
    }
    private static Result<Unit> Execute(string path, string verb, nint owner)
    {
        var info = new ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(), Mask = 0x00000100u | 0x00000400u | (verb == "properties" ? 0x0000000Cu : 0u),
            Window = owner, Verb = verb, File = path, Show = 1
        };
        return ShellExecuteExW(ref info) ? Result<Unit>.Success(Unit.Value) : Failure(Marshal.GetHRForLastWin32Error());
    }
    private static Result<Unit> Failure(int hr) => Result<Unit>.Failure(new(ErrorCode.Unknown, "Windows Shell could not open the requested item.", HResult: hr));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public uint Size, Mask;
        public nint Window;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Verb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Parameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Directory;
        public int Show;
        public nint Instance, IdList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
        public nint ClassKey;
        public uint HotKey;
        public nint IconOrMonitor, Process;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint context, out nint pidl, uint attributes, out uint actualAttributes);
    [DllImport("shell32.dll")] private static extern int SHOpenFolderAndSelectItems(nint pidl, uint count, nint children, uint flags);
}
