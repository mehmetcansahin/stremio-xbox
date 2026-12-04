using System;
using System.Globalization;

namespace Stremio.Account;

/// <summary>Why the sign-in dialog cannot send its form yet.</summary>
internal enum StremioAuthenticationFormError
{
    /// <summary>The form can be sent.</summary>
    None,

    /// <summary>The email address does not look like one.</summary>
    InvalidEmail,

    /// <summary>No password was entered.</summary>
    MissingPassword,

    /// <summary>Sign up: the two passwords differ.</summary>
    PasswordMismatch,

    /// <summary>Sign up: the Terms of Service or the Privacy Policy is not accepted.</summary>
    TermsNotAccepted,
}

/// <summary>What this device holds of a Stremio account.</summary>
internal enum StremioAccountPresence
{
    /// <summary>No account: the local profile.</summary>
    None,

    /// <summary>
    /// A saved session whose user has not loaded: offline at the start, or
    /// the restore is still running or failed. Removing it needs no server.
    /// </summary>
    Saved,

    /// <summary>A user is signed in.</summary>
    SignedIn,

    /// <summary>
    /// An account's removal began and has not cleared this device: what is
    /// left of it stays unread, and unused, until the removal finishes.
    /// </summary>
    RemovalPending,
}

/// <summary>What the account panel's action does.</summary>
internal enum StremioAccountAction
{
    /// <summary>Opens the sign-in: no account is on this device.</summary>
    LinkAccount,

    /// <summary>Signs the user out.</summary>
    SignOut,

    /// <summary>
    /// Removes a saved account whose user did not load, or finishes a
    /// removal that has not cleared this device; offline too.
    /// </summary>
    RemoveFromDevice,
}

/// <summary>Which account rows and actions the Settings General section shows.</summary>
/// <param name="SignedIn">A Stremio account is signed in; Trakt can be pressed.</param>
/// <param name="ShowsSync">Sync account shows; for a saved account whose user did not load, it loads that user first.</param>
/// <param name="TraktConnected">Trakt is connected, so its button logs out.</param>
/// <param name="ShowsAccountLinks">Export data, the calendar subscription and Delete account show.</param>
/// <param name="ShowsChangePassword">Change password shows: the account has an email address.</param>
/// <param name="Action">What the account action, in Settings and the profile menu, does.</param>
internal readonly record struct StremioAccountPanel(
    bool SignedIn,
    bool ShowsSync,
    bool TraktConnected,
    bool ShowsAccountLinks,
    bool ShowsChangePassword,
    StremioAccountAction Action)
{
    /// <summary>The rows for what the device holds of an account.</summary>
    public static StremioAccountPanel For(
        StremioAccountPresence presence,
        StremioAccountUser? user) =>
        presence switch
        {
            StremioAccountPresence.SignedIn when user is not null => new StremioAccountPanel(
                SignedIn: true,
                ShowsSync: true,
                TraktConnected: user.HasActiveTrakt,
                ShowsAccountLinks: true,
                ShowsChangePassword: !string.IsNullOrWhiteSpace(user.Email),
                StremioAccountAction.SignOut),
            StremioAccountPresence.Saved => default(StremioAccountPanel) with
            {
                ShowsSync = true,
                Action = StremioAccountAction.RemoveFromDevice,
            },
            StremioAccountPresence.RemovalPending => default(StremioAccountPanel) with
            {
                Action = StremioAccountAction.RemoveFromDevice,
            },
            _ => default,
        };
}

/// <summary>
/// The account view's rules: the sign-in dialog's checks, the QR link's
/// countdown and the password reset page. The page keeps the controls, the
/// dialogs and the localized text.
/// </summary>
internal static class StremioAccountForm
{
    /// <summary>
    /// Checks the sign-in dialog in the official order: email, password,
    /// then for a sign-up the second password and the terms.
    /// <paramref name="email"/> is the trimmed address.
    /// </summary>
    public static StremioAuthenticationFormError Validate(
        string email,
        string password,
        bool signup,
        string confirmPassword,
        bool termsAccepted,
        bool privacyAccepted)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(password);
        if (!StremioAccountService.LooksLikeEmailAddress(email))
            return StremioAuthenticationFormError.InvalidEmail;
        if (string.IsNullOrWhiteSpace(password))
            return StremioAuthenticationFormError.MissingPassword;
        if (signup && password != confirmPassword)
            return StremioAuthenticationFormError.PasswordMismatch;
        if (signup && (!termsAccepted || !privacyAccepted))
            return StremioAuthenticationFormError.TermsNotAccepted;
        return StremioAuthenticationFormError.None;
    }

    /// <summary>
    /// The QR link's remaining time as minutes and two-digit seconds, after
    /// the localized "Expires in".
    /// </summary>
    public static string LinkExpiry(int remainingSeconds) =>
        string.Create(
            CultureInfo.CurrentCulture,
            $"{remainingSeconds / 60}:{remainingSeconds % 60:00}");

    /// <summary>The official password reset page for <paramref name="email"/>.</summary>
    public static Uri PasswordResetUri(string email)
    {
        ArgumentNullException.ThrowIfNull(email);
        return new Uri(
            "https://www.strem.io/reset-password/" + Uri.EscapeDataString(email),
            UriKind.Absolute);
    }
}
