using System;
using System.Collections.Generic;
using System.Text;

namespace VRCFaceTracking.Core.Params.Data.Mutation;

internal class DisableOnAfk : TrackingMutation
{
    public override string Name => "Disable FT on AFK";

    public override string DisplayName => "離開時停用臉部追蹤";

    public override string Description => "啟用後，偵測到離開電腦（AFK）時會停止向 VRChat 傳送臉部追蹤訊息。";

    public override MutationPriority Step => MutationPriority.Postprocessor; // post-process because we're completely overriding the data with 0s.

    public override bool IsSaved => base.IsSaved;


    public static volatile bool IsAfk; // probably a better way of doing this
    private readonly UnifiedTrackingData _blank = new();

    public override void MutateData(ref UnifiedTrackingData data)
    {
        if(IsAfk)
        {
            data.CopyPropertiesOf(_blank);
        }
    }
}
