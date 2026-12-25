using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace Beacon.Agent;

public static partial class WindowsIdentityInfo
{
    /// <summary>The SID this Windows installation gives its local accounts. Sysprep /generalize replaces it.</summary>
    public static string? MachineSid()
    {
        if (NetUserModalsGet(null, 2, out var buffer) != 0) return null;
        try { return new SecurityIdentifier(Marshal.ReadIntPtr(buffer, IntPtr.Size)).Value; } // USER_MODALS_INFO_2.usrmod2_domain_id
        finally { _ = NetApiBufferFree(buffer); }
    }

    /// <summary>False during Windows setup, first-run setup and audit mode.</summary>
    public static bool SetupFinished()
    {
        using var setup = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup");
        if (setup?.GetValue("SystemSetupInProgress") is int and not 0 || setup?.GetValue("OOBEInProgress") is int and not 0) return false;
        using var state = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Setup\State");
        return state?.GetValue("ImageState") is not string image || image == "IMAGE_STATE_COMPLETE";
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetUserModalsGet(string? server, int level, out IntPtr buffer);

    [LibraryImport("netapi32.dll")]
    private static partial int NetApiBufferFree(IntPtr buffer);
}
