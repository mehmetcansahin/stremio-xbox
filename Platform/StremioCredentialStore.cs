using System;
using System.Linq;
using Windows.Security.Credentials;

namespace Stremio;

internal static class StremioCredentialStore
{
    private const string ResourceName = "Stremio.Xbox.Auth";
    private const string UserName = "stremio-account";

    // HRESULT_FROM_WIN32(ERROR_NOT_FOUND), "Element not found": the locker
    // reports that it holds no such entry.
    private const int ElementNotFound = unchecked((int)0x80070490);

    public static string? TryLoadAuthKey()
    {
        try
        {
            PasswordCredential? credential = FindCredential(new PasswordVault());
            if (credential is null)
                return null;
            credential.RetrievePassword();
            return string.IsNullOrWhiteSpace(credential.Password)
                ? null
                : credential.Password;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveAuthKey(string authKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authKey);
        ClearAuthKey();
        new PasswordVault().Add(new PasswordCredential(
            ResourceName,
            UserName,
            authKey));
    }

    /// <summary>
    /// Removes the saved auth key and returns only once the locker no longer
    /// holds it. Throws when it is still there or the locker cannot be read
    /// to confirm that: while the key may be saved, a sign-out must not be
    /// reported.
    /// </summary>
    public static void ClearAuthKey()
    {
        var vault = new PasswordVault();
        PasswordCredential? credential = FindSavedCredential(vault);
        if (credential is not null)
        {
            try
            {
                vault.Remove(credential);
            }
            catch (Exception exception) when (exception.HResult == ElementNotFound)
            {
                // Already gone; the check below confirms it.
            }

            if (FindSavedCredential(vault) is not null)
            {
                throw new InvalidOperationException(
                    "The saved auth key is still in the credential locker after its removal.");
            }
        }
    }

    // Only the locker's own "not found" counts as absent; any other failure
    // to read it leaves the key possibly saved.
    private static PasswordCredential? FindSavedCredential(PasswordVault vault)
    {
        try
        {
            return FindCredential(vault);
        }
        catch (Exception exception) when (exception.HResult == ElementNotFound)
        {
            return null;
        }
    }

    private static PasswordCredential? FindCredential(PasswordVault vault) =>
        vault.RetrieveAll().FirstOrDefault(credential =>
            string.Equals(credential.Resource, ResourceName, StringComparison.Ordinal) &&
            string.Equals(credential.UserName, UserName, StringComparison.Ordinal));
}
