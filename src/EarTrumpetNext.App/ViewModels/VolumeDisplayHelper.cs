namespace EarTrumpetNext.App.ViewModels;

internal static class VolumeDisplayHelper
{
    public static string FormatVolumeText(bool isVolumeAvailable, double volumePercent) =>
        isVolumeAvailable ? ((int)Math.Round(volumePercent)).ToString() : "--";

    public static string GetSpeakerGlyph(
        bool isVolumeAvailable,
        bool isMuteAvailable,
        double volumePercent,
        bool isMuted)
    {
        if (isMuteAvailable && isMuted) return "\uE74F";
        if (!isVolumeAvailable) return "\uE992";
        if (volumePercent <= 0.1) return isMuteAvailable ? "\uE74F" : "\uE992";
        if (volumePercent < 34) return "\uE993";
        if (volumePercent < 67) return "\uE994";
        return "\uE995";
    }
}
