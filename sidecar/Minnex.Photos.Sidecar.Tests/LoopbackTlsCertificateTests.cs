using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

/// <summary>Verifies ephemeral loopback TLS certificate creation, Kestrel HTTP/2 serving, SHA-256 pinning, and cleanup.</summary>
internal static class LoopbackTlsCertificateTests
{
  public static async Task RunAsync()
  {
    await CreatesCertificateAndServesPinnedHttp2LoopbackAsync();
    Console.WriteLine("LoopbackTlsCertificateTests passed.");
  }

  private static async Task CreatesCertificateAndServesPinnedHttp2LoopbackAsync()
  {
    var loopbackTls = LoopbackTlsCertificate.Create();
    try
    {
      Assert(loopbackTls.Certificate.HasPrivateKey, "Loopback TLS certificate must carry a usable private key.");
      Assert(loopbackTls.CertSha256.Length == 64, $"Expected 64-character SHA-256 hex digest; got {loopbackTls.CertSha256.Length}.");
      var expectedSha256 = Convert.ToHexString(SHA256.HashData(loopbackTls.Certificate.RawData)).ToLowerInvariant();
      Assert(string.Equals(loopbackTls.CertSha256, expectedSha256, StringComparison.Ordinal), "CertSha256 must match the certificate raw DER SHA-256.");

      var builder = WebApplication.CreateBuilder();
      builder.Logging.ClearProviders();
      builder.WebHost.ConfigureKestrel(kestrel =>
      {
        kestrel.Listen(IPAddress.Loopback, 0, listenOptions =>
        {
          listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
          listenOptions.UseHttps(loopbackTls.Certificate);
        });
      });

      var app = builder.Build();
      app.MapGet("/ping", () => Results.Text("pong", "text/plain"));
      await app.StartAsync();
      try
      {
        var baseUrl = app.Urls.First();
        var pinMatched = false;
        using var handler = new SocketsHttpHandler
        {
          UseProxy = false,
          SslOptions =
          {
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
              if (certificate is null)
              {
                return false;
              }

              var actualSha256 = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
              pinMatched = string.Equals(actualSha256, loopbackTls.CertSha256, StringComparison.Ordinal);
              return pinMatched;
            },
          },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/ping")
        {
          Version = HttpVersion.Version20,
          VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert(pinMatched, "TLS handshake must present the exact pinned certificate SHA-256.");
        Assert(response.StatusCode == HttpStatusCode.OK, $"Expected 200 OK over loopback HTTPS; got {(int)response.StatusCode}.");
        Assert(response.Version == HttpVersion.Version20, $"Expected HTTP/2.0 response; got HTTP/{response.Version}.");
        Assert(body == "pong", $"Expected response body 'pong'; got '{body}'.");
      }
      finally
      {
        await app.StopAsync();
        await app.DisposeAsync();
      }
    }
    finally
    {
      loopbackTls.Dispose();
    }
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
