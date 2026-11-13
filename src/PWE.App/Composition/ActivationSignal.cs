using System.Runtime.InteropServices;

namespace PWE.App.Composition;

internal static class ActivationSignal
{
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern uint RegisterWindowMessageW(string value);
    [DllImport("user32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendNotifyMessageW(nint window,uint message,nuint wparam,nint lparam);
    public static uint Register(string instanceKey)=>RegisterWindowMessageW("ProjectWorkspaceExplorer.Show."+instanceKey);
    public static bool Notify(uint message)=>message!=0 && SendNotifyMessageW(new nint(0xffff),message,0,0);
}
