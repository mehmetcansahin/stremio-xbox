namespace Stremio;

internal static class DesktopDevelopmentMode
{
    public static bool IsEnabled
    {
        get
        {
#if DEBUG && STREMIO_QA_CHANNEL
            return true;
#else
            return false;
#endif
        }
    }
}
