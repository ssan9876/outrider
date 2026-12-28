using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Beacon.Agent.Portal;

/// <summary>What the Start menu entry runs, as the signed-in person and without special rights.</summary>
public static partial class PortalWindow
{
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    /// <param name="open">False prints the address instead, for testing.</param>
    public static async Task<int> RunAsync(bool open)
    {
        using var host = new PortalHost(PortalPipe.AskAsync);
        if (open)
        {
            using (Process.Start(new ProcessStartInfo(host.Url) { UseShellExecute = true })) { }
            FreeConsole(); // Closes the console window; the page in the browser is the only thing to see.
        }
        else Console.WriteLine(host.Url);
        await host.RunAsync(CancellationToken.None);
        return 0;
    }
}
