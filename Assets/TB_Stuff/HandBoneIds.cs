/// <summary>
/// OVRSkeleton numbers hand joints in one of two ways, depending on the SDK / runtime setup:
///  - classic OVR numbering: 24 joints, e.g. index tip = 20
///  - OpenXR numbering:      26 joints, e.g. index tip = 10 (and 20 is the RING tip)
/// The scripts name joints with the classic enum. This converts that name to the number the skeleton
/// actually uses, so the right finger is picked either way.
/// </summary>
public static class HandBoneIds
{
    public static bool IsOpenXr(OVRSkeleton s)
    {
        return s != null && s.Bones != null && s.Bones.Count == 26;
    }

    public static int ToIndex(OVRSkeleton.BoneId classic, bool openXr)
    {
        if (!openXr) return (int)classic;

        switch (classic)
        {
            case OVRSkeleton.BoneId.Hand_WristRoot:  return 1;

            case OVRSkeleton.BoneId.Hand_Thumb1:     return 2;
            case OVRSkeleton.BoneId.Hand_Thumb2:     return 3;
            case OVRSkeleton.BoneId.Hand_Thumb3:     return 4;
            case OVRSkeleton.BoneId.Hand_ThumbTip:   return 5;

            case OVRSkeleton.BoneId.Hand_Index1:     return 7;
            case OVRSkeleton.BoneId.Hand_Index2:     return 8;
            case OVRSkeleton.BoneId.Hand_Index3:     return 9;
            case OVRSkeleton.BoneId.Hand_IndexTip:   return 10;

            case OVRSkeleton.BoneId.Hand_Middle1:    return 12;
            case OVRSkeleton.BoneId.Hand_Middle2:    return 13;
            case OVRSkeleton.BoneId.Hand_Middle3:    return 14;
            case OVRSkeleton.BoneId.Hand_MiddleTip:  return 15;

            case OVRSkeleton.BoneId.Hand_Ring1:      return 17;
            case OVRSkeleton.BoneId.Hand_Ring2:      return 18;
            case OVRSkeleton.BoneId.Hand_Ring3:      return 19;
            case OVRSkeleton.BoneId.Hand_RingTip:    return 20;

            case OVRSkeleton.BoneId.Hand_Pinky1:     return 22;
            case OVRSkeleton.BoneId.Hand_Pinky2:     return 23;
            case OVRSkeleton.BoneId.Hand_Pinky3:     return 24;
            case OVRSkeleton.BoneId.Hand_PinkyTip:   return 25;

            default: return (int)classic;
        }
    }
}