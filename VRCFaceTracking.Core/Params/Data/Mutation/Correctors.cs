using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VRCFaceTracking.Core.Params.Expressions;

namespace VRCFaceTracking.Core.Params.Data.Mutation;
public class Correctors : TrackingMutation
{
    public override string Name => "Unified Correctors";

    public override string DisplayName => "統一表情修正器";
    public override string Description => "處理資料以符合 Unified Expressions 規範。";
    public override MutationPriority Step => MutationPriority.Postprocessor;

    [MutationProperty("嘴巴閉合／下顎張開限制", true)]
    public bool mouthClosedFix = true;
    [MutationProperty("嘴唇內縮限制器", true)]
    public bool lipSuckFix = true;
    
    // How much "influence" the opposite eye has on openness
    [MutationProperty("眼瞼混合", true)]
    public float eyeLidBlend = 0.0f;    // 0.00f meaning zero influence, 1.00f meaning the value of each eyelid is the median of both
    
    // For ppl with hardware that provides unpredictable eyeL/R movement
    [MutationProperty("視線對稱化", true)]
    public bool eyeLookSymmetrize = false;
    

    public Correctors()
    {
        _isActive = true;
    }

    private float BlendParam(float currentValue, float influencerValue) => Math.Clamp(currentValue * (1.0f - eyeLidBlend * 0.5f) + influencerValue * (eyeLidBlend * 0.5f), 0.0f, 1.0f);

    private void BlendOpposingParams(ref float leftParam, ref float rightParam)
    {
        leftParam = BlendParam(leftParam, rightParam);
        rightParam = BlendParam(rightParam, leftParam);
    }
    
    private void BlendUnifiedExpressionParams(ref UnifiedTrackingData data, UnifiedExpressions leftExpression, UnifiedExpressions rightExpression) => BlendOpposingParams(ref data.Shapes[(int)leftExpression].Weight, ref data.Shapes[(int)rightExpression].Weight);
    
    // Rust 實作 (native/vrcft-mutation)；載入失敗或回報錯誤時改走下方的託管程式碼。
    private NativeCorrectorsConfig _nativeConfig;

    private bool TryMutateNative(ref UnifiedTrackingData data)
    {
        if (!NativeMutation.Enabled)
        {
            return false;
        }

        _nativeConfig.MouthClosedFix = mouthClosedFix ? (byte)1 : (byte)0;
        _nativeConfig.LipSuckFix = lipSuckFix ? (byte)1 : (byte)0;
        _nativeConfig.EyeLookSymmetrize = eyeLookSymmetrize ? (byte)1 : (byte)0;
        _nativeConfig.EyeLidBlend = eyeLidBlend;

        return NativeMutation.vrcft_correctors_process(ref _nativeConfig,
            ref data.Shapes[0], (nuint)data.Shapes.Length, ref data.Eye.Left, ref data.Eye.Right) == 0;
    }

    public override void MutateData(ref UnifiedTrackingData data)
    {
        if (TryMutateNative(ref data))
        {
            return;
        }

        if (mouthClosedFix)
        {
            data.Shapes[(int)UnifiedExpressions.MouthClosed].Weight =
                Math.Min(
                    data.Shapes[(int)UnifiedExpressions.MouthClosed].Weight,
                    data.Shapes[(int)UnifiedExpressions.JawOpen].Weight
                );
        }

        if (lipSuckFix)
        {
            data.Shapes[(int)UnifiedExpressions.LipSuckLowerLeft].Weight *= (1f - data.Shapes[(int)UnifiedExpressions.MouthLowerDownLeft].Weight);
            data.Shapes[(int)UnifiedExpressions.LipSuckLowerRight].Weight *= (1f - data.Shapes[(int)UnifiedExpressions.MouthLowerDownRight].Weight);
            data.Shapes[(int)UnifiedExpressions.LipSuckUpperLeft].Weight *= (1f - data.Shapes[(int)UnifiedExpressions.MouthUpperUpLeft].Weight);
            data.Shapes[(int)UnifiedExpressions.LipSuckUpperRight].Weight *= (1f - data.Shapes[(int)UnifiedExpressions.MouthUpperUpRight].Weight);
        }

        if (eyeLidBlend > 0.00f)
        {
            BlendOpposingParams(ref data.Eye.Left.Openness, ref data.Eye.Right.Openness);
            BlendUnifiedExpressionParams(ref data, UnifiedExpressions.EyeWideLeft, UnifiedExpressions.EyeWideRight);
            
            // Thx to Hash for suggesting the rest of these
            BlendUnifiedExpressionParams(ref data, UnifiedExpressions.EyeSquintLeft, UnifiedExpressions.EyeSquintRight);
            BlendOpposingParams(ref data.Eye.Left.PupilDiameter_MM, ref data.Eye.Right.PupilDiameter_MM);
            BlendUnifiedExpressionParams(ref data, UnifiedExpressions.BrowPinchLeft, UnifiedExpressions.BrowPinchRight);
            BlendUnifiedExpressionParams(ref data, UnifiedExpressions.BrowLowererLeft, UnifiedExpressions.BrowLowererRight);
            BlendUnifiedExpressionParams(ref data, UnifiedExpressions.BrowInnerUpLeft, UnifiedExpressions.BrowInnerUpRight);
            BlendUnifiedExpressionParams(ref data, UnifiedExpressions.BrowOuterUpLeft, UnifiedExpressions.BrowOuterUpRight);
        }

        if (eyeLookSymmetrize)
        {
            // Easy for Y since human eyes can't rlly diverge that way. We'll just grab the median
            var combinedY = (data.Eye.Right.Gaze.y + data.Eye.Left.Gaze.y) / 2;
            data.Eye.Right.Gaze.y = combinedY;
            data.Eye.Left.Gaze.y = combinedY;
            
            //TODO: Figure out eyex convergence
        }
    }
}
