using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Ephemeral ECDSA P-256 self-signed TLS certificate for loopback HTTP/2 (<c>h2</c>) between the Electron
/// desktop shell and the local engine. Minted fresh per launch and never persisted as a certificate file.
/// On macOS, the in-memory certificate from <see cref="CertificateRequest.CreateSelfSigned"/> is used directly
/// without PKCS#12 re-import, avoiding Keychain writes and the unsupported <see cref="X509KeyStorageFlags.EphemeralKeySet"/> flag.
/// On Windows, <see cref="X509KeyStorageFlags.UserKeySet"/> is required because SChannel cannot perform TLS
/// server handshakes against ephemeral CNG keys, and <see cref="Dispose"/> deletes the temporary user-profile
/// CNG key container on shutdown.
/// On Linux and other platforms, the certificate is loaded in memory with <see cref="X509KeyStorageFlags.EphemeralKeySet"/>.
/// </summary>
internal sealed class LoopbackTlsCertificate : IDisposable
{
  private LoopbackTlsCertificate(X509Certificate2 certificate, string certSha256)
  {
    Certificate = certificate;
    CertSha256 = certSha256;
  }

  public X509Certificate2 Certificate { get; }

  public string CertSha256 { get; }

  public static LoopbackTlsCertificate Create(DateTimeOffset? utcNow = null)
  {
    var now = utcNow ?? DateTimeOffset.UtcNow;
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
        certificateAuthority: false,
        hasPathLengthConstraint: false,
        pathLengthConstraint: 0,
        critical: true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

    var san = new SubjectAlternativeNameBuilder();
    san.AddIpAddress(IPAddress.Loopback);
    san.AddIpAddress(IPAddress.IPv6Loopback);
    san.AddDnsName("localhost");
    request.CertificateExtensions.Add(san.Build());

    var selfSigned = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
    if (OperatingSystem.IsMacOS())
    {
      try
      {
        var certSha256 = Convert.ToHexString(SHA256.HashData(selfSigned.RawData)).ToLowerInvariant();
        return new LoopbackTlsCertificate(selfSigned, certSha256);
      }
      catch
      {
        selfSigned.Dispose();
        throw;
      }
    }

    using (selfSigned)
    {
      var pfxBytes = selfSigned.Export(X509ContentType.Pfx);
      try
      {
        var storageFlags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet
            : X509KeyStorageFlags.EphemeralKeySet;
        var kestrelCertificate = X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            password: null,
            keyStorageFlags: storageFlags);
        var certSha256 = Convert.ToHexString(SHA256.HashData(kestrelCertificate.RawData)).ToLowerInvariant();
        return new LoopbackTlsCertificate(kestrelCertificate, certSha256);
      }
      finally
      {
        CryptographicOperations.ZeroMemory(pfxBytes);
      }
    }
  }

  public void Dispose()
  {
    if (OperatingSystem.IsWindows())
    {
      try
      {
        using var ecdsa = Certificate.GetECDsaPrivateKey();
        if (ecdsa is ECDsaCng cng)
        {
          cng.Key.Delete();
        }
      }
      catch (CryptographicException)
      {
        // Key was already deleted or non-persisted.
      }
    }

    Certificate.Dispose();
  }
}
