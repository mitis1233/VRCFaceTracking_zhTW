using System.Runtime.InteropServices;
using System.Text;

namespace VRCFaceTracking.Core.Services;

/// <summary>
/// P/Invoke bridge to the passthrough engine in <c>vrcft_mutation</c> (native/vrcft-mutation, Rust):
/// sockets, OSC filtering and forwarding all run in Rust threads. If the library is missing, has a
/// different ABI, or reports an internal error, <see cref="OscPassthroughService"/> keeps using its
/// managed implementation. Set VRCFT_DISABLE_NATIVE=1 to force the managed path.
/// </summary>
internal static class NativePassthrough
{
    private const string Lib = "vrcft_mutation";
    private const uint AbiVersion = 1;
    private const uint StatsSize = 56;

    private static volatile bool _disabled;

    public static readonly bool IsAvailable = Probe();

    /// <summary>True while the native engine is loaded and has not failed.</summary>
    public static bool Enabled => IsAvailable && !_disabled;

    public static void Disable() => _disabled = true;

    private static bool Probe()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("VRCFT_DISABLE_NATIVE") == "1")
            {
                return false;
            }

            return vrcft_pt_abi_version() == AbiVersion && vrcft_pt_stats_size() == StatsSize;
        }
        catch (Exception)
        {
            // DllNotFoundException, EntryPointNotFoundException (older library), BadImageFormatException, ...
            return false;
        }
    }

    [DllImport(Lib)] private static extern uint vrcft_pt_abi_version();
    [DllImport(Lib)] private static extern uint vrcft_pt_stats_size();

    [DllImport(Lib)]
    internal static extern IntPtr vrcft_pt_start(ushort inPort, byte[] destIp, nuint destLen, ushort outPort,
        byte allowEye, byte allowFace, out int status, byte[] msg, nuint msgCap);

    [DllImport(Lib)] internal static extern void vrcft_pt_stop(IntPtr h);
    [DllImport(Lib)] internal static extern int vrcft_pt_set_forward(IntPtr h, byte allowEye, byte allowFace);
    [DllImport(Lib)] internal static extern int vrcft_pt_stats(IntPtr h, out NativePassthroughStats stats);
    [DllImport(Lib)] internal static extern int vrcft_pt_last_error(IntPtr h, byte[] buf, nuint cap);
}

/// <summary>Same layout as <c>PtStats</c> in passthrough.rs (56 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativePassthroughStats
{
    public ulong Rx;
    public ulong Fwd;
    public ulong Filtered;
    public ulong SendErrors;

    /// <summary>Milliseconds since eye data last arrived; -1 = never.</summary>
    public long EyeAgeMs;

    /// <summary>Milliseconds since face data last arrived; -1 = never.</summary>
    public long FaceAgeMs;

    public uint Ipv6;
    public uint Failed;
}

/// <summary>
/// One running native passthrough session. Every call is serialized with <see cref="Dispose"/>,
/// so a late poll can never touch a freed handle.
/// </summary>
internal sealed class NativePassthroughSession : IDisposable
{
    public const int StatusBindFailed = 3;
    public const int StatusBadDestination = 2;

    private readonly object _sync = new();
    private IntPtr _h;

    private NativePassthroughSession(IntPtr h) => _h = h;

    public static NativePassthroughSession? TryStart(int inPort, string destination, int outPort,
        bool forwardEye, bool forwardFace, out int status, out string message)
    {
        var dest = Encoding.UTF8.GetBytes(destination);
        var buffer = new byte[512];
        var h = NativePassthrough.vrcft_pt_start((ushort)inPort, dest, (nuint)dest.Length, (ushort)outPort,
            (byte)(forwardEye ? 1 : 0), (byte)(forwardFace ? 1 : 0), out status, buffer, (nuint)buffer.Length);
        message = Decode(buffer);
        return h == IntPtr.Zero ? null : new NativePassthroughSession(h);
    }

    public bool SetForward(bool forwardEye, bool forwardFace)
    {
        lock (_sync)
        {
            return _h != IntPtr.Zero &&
                   NativePassthrough.vrcft_pt_set_forward(_h, (byte)(forwardEye ? 1 : 0), (byte)(forwardFace ? 1 : 0)) == 0;
        }
    }

    public bool TryGetStats(out NativePassthroughStats stats)
    {
        lock (_sync)
        {
            if (_h != IntPtr.Zero && NativePassthrough.vrcft_pt_stats(_h, out stats) == 0)
            {
                return true;
            }
        }

        stats = default;
        return false;
    }

    public string LastError()
    {
        var buffer = new byte[512];
        lock (_sync)
        {
            if (_h == IntPtr.Zero || NativePassthrough.vrcft_pt_last_error(_h, buffer, (nuint)buffer.Length) != 0)
            {
                return "";
            }
        }

        return Decode(buffer);
    }

    private static string Decode(byte[] buffer)
    {
        var length = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_h == IntPtr.Zero)
            {
                return;
            }

            // joins the Rust threads (about 100 ms at most), then frees the session
            NativePassthrough.vrcft_pt_stop(_h);
            _h = IntPtr.Zero;
        }
    }
}
