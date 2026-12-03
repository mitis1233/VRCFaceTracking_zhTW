using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Params.Expressions;

namespace VRCFaceTracking.Core.Params.Data.Mutation;
public class ParameterAdjustment : TrackingMutation
{
    [MutationButton("重設數值")]
    public void Reset()
    {
        for (int i = 0; i < (int)UnifiedExpressions.Max; i++)
        {
        }
    }

    [MutationProperty("眉毛上揚")] public (float, float) eyeBrowRaiser = new(0, 1);
    [MutationProperty("眉毛下壓")] public (float, float) eyeBrowLower = new(0, 1);
    [MutationProperty("眼睛瞇起")] public (float, float) eyeSquint = new(0, 1);
    [MutationProperty("眼睛睜大")] public (float, float) eyeWide = new(0, 1);
    [MutationProperty("臉頰")] public (float, float) cheekPuffSuck = new(0, 1);
    [MutationProperty("臉頰擠壓")] public (float, float) cheekSquint = new(0, 1);
    [MutationProperty("下顎")] public (float, float) jawOpen = new(0, 1);
    [MutationProperty("嘴巴閉合")] public (float, float) mouthClosed = new(0, 1);
    [MutationProperty("下顎左右")] public (float, float) jawX = new(0, 1);
    [MutationProperty("下顎前後")] public (float, float) jawZ = new(0, 1);
    [MutationProperty("嘴唇漏斗")] public (float, float) lipFunnel = new(0, 1);
    [MutationProperty("嘴唇內縮")] public (float, float) lipSuck = new(0, 1);
    [MutationProperty("嘟嘴")] public (float, float) lipPucker = new(0, 1);
    [MutationProperty("張嘴")] public (float, float) mouthOpener = new(0, 1);
    [MutationProperty("微笑")] public (float, float) mouthSmile = new(0, 1);
    [MutationProperty("嘴角下垂")] public (float, float) mouthFrown = new(0, 1);
    [MutationProperty("嘴巴拉伸")] public (float, float) mouthStretch = new(0, 1);
    [MutationProperty("嘴巴收緊")] public (float, float) mouthTightener = new(0, 1);
    [MutationProperty("嘴唇緊壓")] public (float, float) mouthPress = new(0, 1);
    [MutationProperty("嘴巴左右")] public (float, float) mouthX = new(0, 1);
    [MutationProperty("嘴巴上提")] public (float, float) mouthRaiser = new(0, 1);
    [MutationProperty("鼻子")] public (float, float) nose = new(0, 1);
    [MutationProperty("鼻子嫌惡")] public (float, float) noseSneer = new(0, 1);
    [MutationProperty("脖子")] public (float, float) neck = new(0, 1);
    [MutationProperty("吐舌")] public (float, float) tongueOut = new(0, 1);
    [MutationProperty("舌頭方向")] public (float, float) tongueMove = new(0, 1);
    [MutationProperty("舌頭其他")] public (float, float) tongueOther = new(0, 1);

    [MutationProperty("頭部旋轉（左右轉動）")] public (float, float) headRotationYaw = new(-1, 1);
    [MutationProperty("頭部旋轉（上下傾斜）")] public (float, float) headRotationPitch = new(-1, 1);
    [MutationProperty("頭部旋轉（側向傾斜）")] public (float, float) headRotationRoll = new(-1, 1);
    [MutationProperty("頭部位置（左右）")] public (float, float) headPositionX = new(-1, 1);
    [MutationProperty("頭部位置（上下）")] public (float, float) headPositionY = new(-1, 1);
    [MutationProperty("頭部位置（前後）")] public (float, float) headPositionZ = new(-1, 1);

    public override string Name => "Parameter Adjustment";

    public override string DisplayName => "參數調整";

    public override string Description => "調整 VRCFaceTracking 參數。";

    public override MutationPriority Step => MutationPriority.None;

    float Range(float value, float floor, float ceil) => (value - floor) / (ceil - floor);

    float SetRange(ref UnifiedExpressionShape shape, (float, float) ranges) => shape.Weight = Range(shape.Weight, ranges.Item1, ranges.Item2);
    float SetRange(ref float value, (float, float) ranges) => value = Range(value, ranges.Item1, ranges.Item2);


    // Rust 實作 (native/vrcft-mutation)。範圍順序須與 native/vrcft-mutation/src/tables.rs 的群組順序一致。
    private readonly float[] _nativeRanges = new float[66];

    private bool TryMutateNative(ref UnifiedTrackingData data)
    {
        if (!NativeMutation.Enabled)
        {
            return false;
        }

        _nativeRanges[0] = eyeBrowRaiser.Item1; _nativeRanges[1] = eyeBrowRaiser.Item2;
        _nativeRanges[2] = eyeBrowLower.Item1; _nativeRanges[3] = eyeBrowLower.Item2;
        _nativeRanges[4] = eyeSquint.Item1; _nativeRanges[5] = eyeSquint.Item2;
        _nativeRanges[6] = eyeWide.Item1; _nativeRanges[7] = eyeWide.Item2;
        _nativeRanges[8] = cheekPuffSuck.Item1; _nativeRanges[9] = cheekPuffSuck.Item2;
        _nativeRanges[10] = cheekSquint.Item1; _nativeRanges[11] = cheekSquint.Item2;
        _nativeRanges[12] = jawOpen.Item1; _nativeRanges[13] = jawOpen.Item2;
        _nativeRanges[14] = mouthClosed.Item1; _nativeRanges[15] = mouthClosed.Item2;
        _nativeRanges[16] = jawX.Item1; _nativeRanges[17] = jawX.Item2;
        _nativeRanges[18] = jawZ.Item1; _nativeRanges[19] = jawZ.Item2;
        _nativeRanges[20] = lipFunnel.Item1; _nativeRanges[21] = lipFunnel.Item2;
        _nativeRanges[22] = lipSuck.Item1; _nativeRanges[23] = lipSuck.Item2;
        _nativeRanges[24] = lipPucker.Item1; _nativeRanges[25] = lipPucker.Item2;
        _nativeRanges[26] = mouthOpener.Item1; _nativeRanges[27] = mouthOpener.Item2;
        _nativeRanges[28] = mouthSmile.Item1; _nativeRanges[29] = mouthSmile.Item2;
        _nativeRanges[30] = mouthFrown.Item1; _nativeRanges[31] = mouthFrown.Item2;
        _nativeRanges[32] = mouthStretch.Item1; _nativeRanges[33] = mouthStretch.Item2;
        _nativeRanges[34] = mouthTightener.Item1; _nativeRanges[35] = mouthTightener.Item2;
        _nativeRanges[36] = mouthPress.Item1; _nativeRanges[37] = mouthPress.Item2;
        _nativeRanges[38] = mouthX.Item1; _nativeRanges[39] = mouthX.Item2;
        _nativeRanges[40] = mouthRaiser.Item1; _nativeRanges[41] = mouthRaiser.Item2;
        _nativeRanges[42] = nose.Item1; _nativeRanges[43] = nose.Item2;
        _nativeRanges[44] = noseSneer.Item1; _nativeRanges[45] = noseSneer.Item2;
        _nativeRanges[46] = neck.Item1; _nativeRanges[47] = neck.Item2;
        _nativeRanges[48] = tongueOut.Item1; _nativeRanges[49] = tongueOut.Item2;
        _nativeRanges[50] = tongueMove.Item1; _nativeRanges[51] = tongueMove.Item2;
        _nativeRanges[52] = tongueOther.Item1; _nativeRanges[53] = tongueOther.Item2;
        _nativeRanges[54] = headRotationYaw.Item1; _nativeRanges[55] = headRotationYaw.Item2;
        _nativeRanges[56] = headRotationPitch.Item1; _nativeRanges[57] = headRotationPitch.Item2;
        _nativeRanges[58] = headRotationRoll.Item1; _nativeRanges[59] = headRotationRoll.Item2;
        _nativeRanges[60] = headPositionX.Item1; _nativeRanges[61] = headPositionX.Item2;
        _nativeRanges[62] = headPositionY.Item1; _nativeRanges[63] = headPositionY.Item2;
        _nativeRanges[64] = headPositionZ.Item1; _nativeRanges[65] = headPositionZ.Item2;

        return NativeMutation.vrcft_adjust_process(ref _nativeRanges[0],
            ref data.Shapes[0], (nuint)data.Shapes.Length, ref data.Head) == 0;
    }

    public override void MutateData(ref UnifiedTrackingData data)
    {
        if (TryMutateNative(ref data))
        {
            return;
        }

        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowInnerUpLeft], eyeBrowRaiser);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowInnerUpRight], eyeBrowRaiser);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowOuterUpLeft], eyeBrowRaiser);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowOuterUpRight], eyeBrowRaiser);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowLowererLeft], eyeBrowLower);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowLowererRight], eyeBrowLower);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowPinchLeft], eyeBrowLower);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.BrowPinchRight], eyeBrowLower);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.CheekPuffLeft], cheekPuffSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.CheekPuffRight], cheekPuffSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.CheekSuckLeft], cheekPuffSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.CheekSuckRight], cheekPuffSuck);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.CheekSquintLeft], cheekSquint);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.CheekSquintRight], cheekSquint);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.EyeSquintLeft], eyeSquint);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.EyeSquintRight], eyeSquint);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.EyeWideLeft], eyeWide);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.EyeWideRight], eyeWide);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.JawBackward], jawZ);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.JawForward], jawZ);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.JawClench], jawOpen);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.JawMandibleRaise], jawOpen);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.JawOpen], jawOpen);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthClosed], mouthClosed);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.JawLeft], jawX);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.JawRight], jawX);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipFunnelLowerLeft], lipFunnel);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipFunnelLowerRight], lipFunnel);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipFunnelUpperLeft], lipFunnel);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipFunnelUpperRight], lipFunnel);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipPuckerLowerLeft], lipPucker);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipPuckerLowerRight], lipPucker);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipPuckerUpperLeft], lipPucker);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipPuckerUpperRight], lipPucker);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipSuckCornerLeft], lipSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipSuckCornerRight], lipSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipSuckUpperLeft], lipSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipSuckUpperRight], lipSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipSuckLowerLeft], lipSuck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.LipSuckLowerRight], lipSuck);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthUpperDeepenLeft], mouthOpener);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthUpperDeepenRight], mouthOpener);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthUpperUpLeft], mouthOpener);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthUpperUpRight], mouthOpener);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthLowerDownLeft], mouthOpener);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthLowerDownRight], mouthOpener);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthCornerPullLeft], mouthSmile);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthCornerPullRight], mouthSmile);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthCornerSlantLeft], mouthSmile);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthCornerSlantRight], mouthSmile);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthFrownLeft], mouthFrown);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthFrownRight], mouthFrown);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthStretchLeft], mouthStretch);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthStretchRight], mouthStretch);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthTightenerLeft], mouthTightener);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthTightenerRight], mouthTightener);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthPressRight], mouthPress);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthPressLeft], mouthPress);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthUpperLeft], mouthX);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthUpperRight], mouthX);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthLowerLeft], mouthX);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthLowerRight], mouthX);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthRaiserLower], mouthRaiser);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.MouthRaiserUpper], mouthRaiser);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.NasalConstrictLeft], nose);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.NasalConstrictRight], nose);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.NasalDilationLeft], nose);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.NasalDilationRight], nose);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.NoseSneerLeft], noseSneer);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.NoseSneerRight], noseSneer);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.NeckFlexLeft], neck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.NeckFlexRight], neck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.SoftPalateClose], neck);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.ThroatSwallow], neck);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueBendDown], tongueMove);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueCurlUp], tongueMove);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueDown], tongueMove);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueUp], tongueMove);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueLeft], tongueMove);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueRight], tongueMove);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueTwistLeft], tongueOther);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueTwistRight], tongueOther);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueOut], tongueOut);

        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueFlat], tongueOther);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueSquish], tongueOther);
        SetRange(ref data.Shapes[(int)UnifiedExpressions.TongueRoll], tongueOther);

        SetRange(ref data.Head.HeadYaw, headRotationYaw);
        SetRange(ref data.Head.HeadPitch, headRotationPitch);
        SetRange(ref data.Head.HeadRoll, headRotationRoll);

        SetRange(ref data.Head.HeadPosX, headPositionX);
        SetRange(ref data.Head.HeadPosY, headPositionY);
        SetRange(ref data.Head.HeadPosZ, headPositionZ);
    }
}
