using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Spruit.EventHubs.Storage;

/// <summary>What is known of a certificate that was refused. It only chooses the words of an error, and never whether there is another try.</summary>
internal enum CertificateRefusal
{
    /// <summary>It was refused, and nothing says that the reason below is the only one.</summary>
    Refused,

    /// <summary>
    /// The system cannot follow it back to a certificate that the machine trusts, and finds nothing else wrong. So one in between can be
    /// missing (decision 0106, point 2). A certificate of an attacker's own making looks the same. An error that speaks of installing the
    /// missing one has to say beside it: only one that comes from whoever runs the server or the proxy, and never from this connection.
    /// </summary>
    PartMayBeMissing,
}

/// <summary>Spruit's word in the check of a server's certificate: it accepts what .NET has found to be sound, and nothing else.</summary>
internal static class CertificateCheck
{
    /// <summary>.NET tells the reason of a refusal by a value here alone. Everywhere else, it is only in the text of an exception.</summary>
    /// <param name="sender">Not needed.</param>
    /// <param name="certificate">Not needed: .NET has checked it, its name included.</param>
    /// <param name="chain">What .NET has found, for the note. Nothing here changes it or builds it again, which could ask other hosts.</param>
    /// <param name="errors">All that .NET has found wrong.</param>
    public static bool IsSound(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        Note(chain, errors);
        return errors == SslPolicyErrors.None;
    }

    /// <summary>
    /// Tells the try that has opened this connection. Another try can wait for the same connection, and hears nothing. That is better than
    /// a note that belongs to something else.
    /// </summary>
    private static void Note(X509Chain? chain, SslPolicyErrors errors)
    {
        if (StorageTry.OnItsWay is { } current)
        {
            current.Certificate =
                errors == SslPolicyErrors.None ? null
                : errors == SslPolicyErrors.RemoteCertificateChainErrors && IsOnlyIncomplete(chain?.ChainStatus)
                    ? CertificateRefusal.PartMayBeMissing
                : CertificateRefusal.Refused;
        }
    }

    /// <summary>Whether that a part is missing is all that is wrong with a chain.</summary>
    /// <param name="found">What the system has found. Null without a chain.</param>
    public static bool IsOnlyIncomplete(X509ChainStatus[]? found) =>
        found is { Length: > 0 } && Array.TrueForAll(found, one => one.Status == X509ChainStatusFlags.PartialChain);
}
