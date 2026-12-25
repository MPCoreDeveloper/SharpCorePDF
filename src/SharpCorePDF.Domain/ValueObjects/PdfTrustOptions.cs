using System.Security.Cryptography.X509Certificates;

namespace SharpCorePDF.Domain.ValueObjects;

/// <summary>
/// The trust anchors a validation is measured against, and the two boundaries this release states rather
/// than crosses.
/// </summary>
/// <remarks>
/// Passing no <see cref="PdfTrustOptions"/> at all reports <see cref="PdfTrustResult.NotEvaluated"/>.
/// Passing them evaluates the chain against exactly <see cref="ExtraRoots"/>: the machine store is never
/// consulted implicitly, because a library that answers "trusted" on a machine it did not choose is
/// answering a different question than the caller asked.
/// </remarks>
public sealed record PdfTrustOptions
{
    /// <summary>
    /// Gets the roots the caller trusts. An empty list still evaluates the chain, against no anchor at
    /// all, which is what proves a document is signed by a certificate the caller already knows.
    /// </summary>
    public IReadOnlyList<X509Certificate2>? ExtraRoots { get; init; }

    /// <summary>
    /// Gets a value indicating whether a revocation check should be attempted online.
    /// </summary>
    /// <remarks>
    /// Not implemented in this release, on purpose: a PDF library that quietly contacts a responder
    /// during validation is a privacy and a latency problem. Setting this to <see langword="true"/>
    /// yields a <see cref="PdfSignatureProblemKind.OnlineRevocationUnsupported"/> problem and no network
    /// call; revocation data embedded in the CMS is still reported.
    /// </remarks>
    public bool AllowOnlineRevocationCheck { get; init; }

    /// <summary>Gets a value indicating whether the time of an embedded timestamp is itself checked.</summary>
    /// <remarks>
    /// <para>
    /// Not implemented in this release, and the default says so: a signature that carries a token is reported
    /// as time-stamped, and a token that cannot be read as a CMS structure becomes
    /// <see cref="PdfSignatureProblemKind.TimestampInvalid"/>, which is a statement about the token's shape
    /// and not about its time. Verifying the authority's own signature over the token needs trust anchors
    /// this release does not accept.
    /// </para>
    /// <para>
    /// Setting this to <see langword="true"/> therefore yields a
    /// <see cref="PdfSignatureProblemKind.TimestampTrustUnsupported"/> problem on every signature that
    /// carries a token, and no check is made — the same shape
    /// <see cref="AllowOnlineRevocationCheck"/> has, so a caller who asks for a check that does not happen is
    /// told rather than left to assume it happened.
    /// </para>
    /// </remarks>
    public bool CheckTimestampTrust { get; init; }
}
