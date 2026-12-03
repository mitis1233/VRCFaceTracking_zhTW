using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Params.Expressions;

namespace VRCFaceTracking.Core.Params.Data.Mutation;

/// <summary>
/// P/Invoke bridge to <c>vrcft_mutation</c> (native/vrcft-mutation, Rust).
/// If the library is missing, has a different ABI, or ever returns an error, every caller
/// silently keeps using its original managed code, so the native path can only add speed.
/// Set the environment variable VRCFT_DISABLE_NATIVE=1 to force the managed path.
/// </summary>
internal static class NativeMutation
{
    private const string Lib = "vrcft_mutation";
    private const uint AbiVersion = 1;
    private const int AdjustConfigLength = (27 + 6) * 2; // (floor, ceil) per ParameterAdjustment range

    private static volatile bool _disabled;

    public static readonly bool IsAvailable = Probe();

    /// <summary>True while the native library is loaded and has not failed.</summary>
    public static bool Enabled => IsAvailable && !_disabled;

    public static void Disable(ILogger? logger, string who)
    {
        _disabled = true;
        logger?.LogWarning($"原生變異模組 ({who}) 回報錯誤，改用託管程式碼。");
    }

    private static bool Probe()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("VRCFT_DISABLE_NATIVE") == "1")
            {
                return false;
            }

            return vrcft_abi_version() == AbiVersion
                   && vrcft_shape_count() == (uint)UnifiedExpressions.Max
                   && vrcft_adjust_config_len() == AdjustConfigLength;
        }
        catch (Exception)
        {
            // DllNotFoundException, EntryPointNotFoundException, BadImageFormatException, ...
            return false;
        }
    }

    [DllImport(Lib)] private static extern uint vrcft_abi_version();
    [DllImport(Lib)] private static extern uint vrcft_shape_count();
    [DllImport(Lib)] private static extern uint vrcft_adjust_config_len();

    [DllImport(Lib)] internal static extern IntPtr vrcft_filter_new();
    [DllImport(Lib)] internal static extern void vrcft_filter_free(IntPtr h);
    [DllImport(Lib)]
    internal static extern int vrcft_filter_process(IntPtr h, float minCutoff, float beta, float dCutoff,
        ref UnifiedExpressionShape shapes, nuint shapesLen,
        ref UnifiedSingleEyeData left, ref UnifiedSingleEyeData right, ref UnifiedHeadData head);

    [DllImport(Lib)] internal static extern IntPtr vrcft_calibration_new();
    [DllImport(Lib)] internal static extern void vrcft_calibration_free(IntPtr h);
    [DllImport(Lib)] internal static extern int vrcft_calibration_clear(IntPtr h);
    [DllImport(Lib)]
    internal static extern int vrcft_calibration_set_state(IntPtr h, ref float max, ref float progress, nuint len);
    [DllImport(Lib)]
    internal static extern int vrcft_calibration_get_state(IntPtr h, ref float max, ref float progress, nuint len);
    [DllImport(Lib)]
    internal static extern int vrcft_calibration_process(IntPtr h, byte continuous, float blend,
        ref UnifiedExpressionShape shapes, nuint shapesLen, ref byte saturated);

    [DllImport(Lib)]
    internal static extern int vrcft_adjust_process(ref float cfg,
        ref UnifiedExpressionShape shapes, nuint shapesLen, ref UnifiedHeadData head);

    [DllImport(Lib)]
    internal static extern int vrcft_correctors_process(ref NativeCorrectorsConfig cfg,
        ref UnifiedExpressionShape shapes, nuint shapesLen,
        ref UnifiedSingleEyeData left, ref UnifiedSingleEyeData right);
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeCorrectorsConfig
{
    public byte MouthClosedFix;
    public byte LipSuckFix;
    public byte EyeLookSymmetrize;
    public byte Pad;
    public float EyeLidBlend;
}

/// <summary>Owns the native One Euro filter bank (all shapes, both eyes, head).</summary>
internal sealed class NativeFilter : IDisposable
{
    private IntPtr _h = NativeMutation.vrcft_filter_new();

    public bool TryProcess(float minCutoff, float beta, float dCutoff, UnifiedTrackingData data)
    {
        var h = _h;
        if (h == IntPtr.Zero)
        {
            return false;
        }

        return NativeMutation.vrcft_filter_process(h, minCutoff, beta, dCutoff,
            ref data.Shapes[0], (nuint)data.Shapes.Length,
            ref data.Eye.Left, ref data.Eye.Right, ref data.Head) == 0;
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _h, IntPtr.Zero);
        if (h != IntPtr.Zero)
        {
            NativeMutation.vrcft_filter_free(h);
        }

        GC.SuppressFinalize(this);
    }

    ~NativeFilter() => Dispose();
}

/// <summary>Owns the native calibration windows and mirrors max/progress into the saved CalibrationData.</summary>
internal sealed class NativeCalibration : IDisposable
{
    private const int Count = (int)UnifiedExpressions.Max;
    private IntPtr _h = NativeMutation.vrcft_calibration_new();
    private readonly float[] _max = new float[Count];
    private readonly float[] _progress = new float[Count];
    private readonly byte[] _saturated = new byte[Count];

    /// <summary>Pushes the values restored from LocalSettings (only max and progress are persisted).</summary>
    public bool SetState(Calibration.CalibrationData calData)
    {
        var h = _h;
        if (h == IntPtr.Zero)
        {
            return false;
        }

        for (var i = 0; i < Count; i++)
        {
            _max[i] = calData.Shapes[i].max;
            _progress[i] = calData.Shapes[i].progress;
        }

        return NativeMutation.vrcft_calibration_set_state(h, ref _max[0], ref _progress[0], (nuint)Count) == 0;
    }

    public bool Clear()
    {
        var h = _h;
        return h != IntPtr.Zero && NativeMutation.vrcft_calibration_clear(h) == 0;
    }

    public bool TryProcess(bool continuous, float blend, UnifiedTrackingData data,
        Calibration.CalibrationData calData, ILogger? logger)
    {
        var h = _h;
        if (h == IntPtr.Zero)
        {
            return false;
        }

        Array.Clear(_saturated);
        if (NativeMutation.vrcft_calibration_process(h, continuous ? (byte)1 : (byte)0, blend,
                ref data.Shapes[0], (nuint)data.Shapes.Length, ref _saturated[0]) != 0)
        {
            return false;
        }

        if (NativeMutation.vrcft_calibration_get_state(h, ref _max[0], ref _progress[0], (nuint)Count) != 0)
        {
            return false;
        }

        for (var i = 0; i < Count; i++)
        {
            var shape = calData.Shapes[i];
            shape.max = _max[i];
            shape.progress = _progress[i];
            if (_saturated[i] != 0)
            {
                logger?.LogDebug($"資料已使視窗飽和：{shape.name}。");
            }
        }

        return true;
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _h, IntPtr.Zero);
        if (h != IntPtr.Zero)
        {
            NativeMutation.vrcft_calibration_free(h);
        }

        GC.SuppressFinalize(this);
    }

    ~NativeCalibration() => Dispose();
}
