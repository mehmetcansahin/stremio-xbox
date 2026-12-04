using System;
using Stremio.Account;

namespace Stremio;

/// <summary>
/// The auth key in the Windows credential locker.
/// </summary>
internal sealed class WindowsCredentialStorage : IStremioCredentialStorage
{
    public string? TryLoadAuthKey() => StremioCredentialStore.TryLoadAuthKey();

    public void SaveAuthKey(string authKey) => StremioCredentialStore.SaveAuthKey(authKey);

    public void ClearAuthKey()
    {
        try
        {
            StremioCredentialStore.ClearAuthKey();
        }
        catch (Exception exception)
        {
            throw new StremioCredentialRemovalException(exception);
        }
    }
}
