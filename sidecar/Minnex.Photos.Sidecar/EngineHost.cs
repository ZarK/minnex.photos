using Microsoft.AspNetCore.Builder;

namespace Minnex.Photos.Sidecar;

/// <summary>How the engine's web host is made.</summary>
internal static class EngineHost
{
  internal const string UseNetworkFrameworkSwitch = "System.Net.Security.UseNetworkFramework";

  /// <summary>
  /// Enables macOS Network.framework TLS so direct connections to TLS 1.3-only Minnex Node gateways
  /// do not fail in Apple's legacy SecureTransport with <c>bad protocol version</c>.
  /// Must run before any <c>HttpClient</c>, <c>SslStream</c>, or host builder is created.
  /// </summary>
  internal static void ConfigureMacOsTls(bool isMacOs, Action<string, bool>? setSwitch = null)
  {
    if (isMacOs)
    {
      (setSwitch ?? AppContext.SetSwitch)(UseNetworkFrameworkSwitch, true);
    }
  }

  /// <summary>
  /// The host builder reads <c>appsettings.json</c> and <c>appsettings.&lt;environment&gt;.json</c> with a file watcher
  /// on the working directory. A rename there can make the watcher throw on its own thread
  /// (<c>PhysicalFilesWatcher.OnFileSystemEntryChange</c> cuts the changed path by the length of the watched root),
  /// and an exception on that thread ends the process. The engine reads no <c>appsettings</c> file, so nothing watches.
  /// </summary>
  public static WebApplicationBuilder CreateBuilder(string[] args)
  {
    Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");
    return WebApplication.CreateSlimBuilder(args);
  }
}
