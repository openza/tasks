# Does what Windows does when a notification is pressed: starts the registered server and hands it the answer.
param([string]$Arguments, [string]$Snooze, [string]$Out)
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct InputData { [MarshalAs(UnmanagedType.LPWStr)] public string Key; [MarshalAs(UnmanagedType.LPWStr)] public string Value; }
[ComImport, Guid("53E31837-6600-4A81-9395-75CFFE746F94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface INotificationActivationCallback {
    void Activate([MarshalAs(UnmanagedType.LPWStr)] string appId, [MarshalAs(UnmanagedType.LPWStr)] string args,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 3)] InputData[] data, uint count);
}
public static class Press {
    public static void Send(string appId, string args, string snooze) {
        var server = (INotificationActivationCallback)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9B0F6A52-3C41-4E0B-9C6A-7E2D5B1A8F10")));
        var data = new[] { new InputData { Key = "snooze", Value = snooze } };
        server.Activate(appId, args, data, 1);
    }
}
'@
try { [Press]::Send('Openza.OpenzaTasks_q7pgk2crrc53t!App', $Arguments, $Snooze); $answer = 'sent' } catch { $answer = "$_" }
Set-Content $Out $answer
