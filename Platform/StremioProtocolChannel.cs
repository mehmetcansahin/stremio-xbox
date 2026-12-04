using Stremio.Addons;
using Windows.ApplicationModel;

namespace Stremio;

internal static class StremioProtocolChannel
{
    public static bool AllowsQaProtocol
    {
        get
        {
            string? packageIdentityName = null;
            try
            {
                packageIdentityName = Package.Current.Id.Name;
            }
            catch
            {
            }

            return StremioProtocolAccessPolicy.AllowsQaProtocol(
                packageIdentityName,
                DesktopDevelopmentMode.IsEnabled);
        }
    }
}
