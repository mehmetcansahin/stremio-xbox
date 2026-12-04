using System;

namespace Stremio.Account;

/// <summary>
/// Where the signed-in account's auth key is kept between launches.
/// </summary>
internal interface IStremioCredentialStorage
{
    /// <summary>The saved auth key; null when there is none or it cannot be read.</summary>
    string? TryLoadAuthKey();

    void SaveAuthKey(string authKey);

    /// <summary>
    /// Removes the saved auth key, returning only once none is saved.
    /// Throws <see cref="StremioCredentialRemovalException"/> when it is
    /// still saved or its absence cannot be confirmed.
    /// </summary>
    void ClearAuthKey();
}

/// <summary>
/// The saved auth key may still be on this device: removing it failed, or
/// its absence could not be confirmed. This is never a sign-out; the next
/// start finishes the removal before it reads the account's data.
/// </summary>
internal sealed class StremioCredentialRemovalException(Exception innerException)
    : Exception("The saved auth key could not be removed.", innerException);
