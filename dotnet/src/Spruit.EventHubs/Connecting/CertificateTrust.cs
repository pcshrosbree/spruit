using System.Security.Cryptography.X509Certificates;

namespace Spruit.EventHubs.Connecting;

/// <summary>By which settings .NET follows a server's certificate back to one that the machine trusts, for storage and for a hub.</summary>
internal static class CertificateTrust
{
    /// <summary>
    /// The settings, made anew for each caller: they can be changed, and nobody's change may reach another connection. Whoever uses them has
    /// to leave the check of the name to .NET, and accept only what .NET has found to be sound.
    /// </summary>
    public static X509ChainPolicy CreatePolicy() =>
        // Whoever answers can write any address into a certificate. These settings tell .NET to ask none of them (decision 0106).
        // The three stand together: this takes the place of what .NET would set for the chain. By itself, it would ask whether a
        // certificate has been withdrawn.
        // On macOS, we haven't been able to confirm that nothing is fetched while a certificate is checked, and the documentation
        // doesn't promise it there (decision 0115).
        new()
        {
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck,
            TrustMode = X509ChainTrustMode.System,
        };
}
