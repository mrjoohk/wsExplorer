using System.Runtime.InteropServices;

namespace PWE.Windows.Deployment;

/// <summary>Deviceless SMB connections (no drive letter) made with a saved account, and lookup of existing ones.</summary>
internal static class SmbConnectionInterop
{
    private const int ResourceTypeDisk = 1;
    private const int NerrUseNotFound = 2250;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope, Type, DisplayType, Usage;
        public string? LocalName, RemoteName, Comment, Provider;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UseInfo2
    {
        public nint Local, Remote, Password;
        public int Status, AsgType, RefCount, UseCount;
        public nint UserName, DomainName;
    }

    // The password is passed as a NUL-terminated char[] so the caller can clear it; a string could not be cleared.
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2W(ref NetResource resource, [In] char[]? password, string? userName, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUseGetInfo(string? serverName, string useName, int level, out nint buffer);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(nint buffer);

    /// <summary>Adds a temporary connection (not remembered at logon). Returns the Win32 code; the password array is cleared.</summary>
    public static int Add(string shareUnc, string userName, char[]? password)
    {
        char[]? terminated = null;
        try
        {
            if (password is not null)
            {
                terminated = new char[password.Length + 1];
                password.CopyTo(terminated, 0);
            }
            var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = shareUnc };
            return WNetAddConnection2W(ref resource, terminated, userName, 0);
        }
        finally
        {
            if (terminated is not null) Array.Clear(terminated);
            if (password is not null) Array.Clear(password);
        }
    }

    /// <summary>Drops a connection this app added; open files keep it alive (force is false).</summary>
    public static int Cancel(string shareUnc) => WNetCancelConnection2W(shareUnc, 0, false);

    /// <summary>The account ("DOMAIN\user") of an existing connection to the share, "" when unknown, null when there is none.</summary>
    public static string? ExistingUser(string shareUnc)
    {
        int status = NetUseGetInfo(null, shareUnc, 2, out var buffer);
        try
        {
            if (status == NerrUseNotFound || status != 0 || buffer == 0) return status == 0 ? "" : null;
            var info = Marshal.PtrToStructure<UseInfo2>(buffer);
            var user = Marshal.PtrToStringUni(info.UserName) ?? "";
            var domain = Marshal.PtrToStringUni(info.DomainName) ?? "";
            return domain.Length == 0 ? user : domain + "\\" + user;
        }
        finally { if (buffer != 0) NetApiBufferFree(buffer); }
    }
}
