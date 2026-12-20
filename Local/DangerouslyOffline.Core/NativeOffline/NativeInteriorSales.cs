namespace DangerouslyOffline.Core;

// Verified against 337337. Keep the source catalogue for existing entitlements and bundle grants.
// Only the standalone offers and their individual livery aliases are withdrawn. See docs/v2/INTERIOR-REVIEW.md.
internal static class NativeInteriorSales
{
    internal static bool Withdrawn(string sku)=>sku is
        "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_008" or
        "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_009" or
        "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_010" or
        "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_011" or
        "FORC_FDEV_V_MEV_ANACONDA_MKII_PACK_011" or
        "FORC_FDEV_V_LANDER01_INT_PACK_001" or
        "FORC_FDEV_V_LANDER01_INT_PACK_002" or
        "FORC_FDEV_V_LANDER01_INT_PACK_003" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1000" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1001" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1002" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1003" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1004" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1005" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1008" or
        "FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1009" or
        "FORC_FDEV_V_ANACONDA_MKII_KIT_1008" or
        "FORC_FDEV_V_ANACONDA_MKII_KIT_1009" or
        "FORC_FDEV_V_LANDER01_KIT_1001" or
        "FORC_FDEV_V_LANDER01_KIT_1002" or
        "FORC_FDEV_V_LANDER01_KIT_1003" or
        "FORC_FDEV_V_LANDER01_KIT_1004" or
        "FORC_FDEV_V_LANDER01_KIT_1005" or
        "FORC_FDEV_V_LANDER01_KIT_1006";
}
