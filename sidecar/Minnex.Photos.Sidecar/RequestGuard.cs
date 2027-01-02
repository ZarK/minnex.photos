// The request checks of the surfaces contract, in its order: Host, token, Origin, content type, plus
// Zero-Trust dual-boundary enforcement for gateway-forwarded and paired remote viewers.

using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Photos.Sidecar;

internal static class RequestGuard
{
  /// <summary>The capability API; every other path except /health and /auth belongs to the app itself.</summary>
  public const string ApiPrefix = "/api/v1";

  /// <summary>Marks requests authenticated solely as a paired remote viewer without host-local credentials.</summary>
  public const string PairedViewerOnlyItem = "minnex.pairedViewerOnly";

  /// <summary>Marks requests forwarded by the loopback Minnex Node gateway under the app's mounted subpath.</summary>
  public const string GatewayForwardedItem = "minnex.gatewayForwarded";

  /// <summary>Trusted external host authority forwarded by the loopback Minnex Node HTTPS gateway.</summary>
  public const string GatewayForwardedHostItem = "minnex.gatewayForwardedHost";

  /// <summary>Trusted external scheme + host origin forwarded by the loopback Minnex Node gateway.</summary>
  public const string GatewayForwardedOriginItem = "minnex.gatewayForwardedOrigin";

  private const string SignInPage = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Minnex Photos</title></head>"
      + "<body style=\"font:16px system-ui;margin:4rem auto;max-width:32rem\"><h1 style=\"font-size:1.4rem\">Open Minnex Photos again</h1>"
      + "<p>This page needs a new start of the app. Open Minnex Photos from its window, or run <code>minnex-photos open</code>.</p></body></html>";

  /// <param name="app">The engine.</param>
  /// <param name="launch">The token of this launch.</param>
  /// <param name="serveNetwork">Whether other devices may reach the engine under other names; they come in with the access key or a paired device token.</param>
  public static IApplicationBuilder UseRequestGuard(this IApplicationBuilder app, EngineLaunch launch, bool serveNetwork) =>
      app.UseRequestGuard(launch, () => serveNetwork, isPairedDeviceToken: null, allowEdits: null, activeLibraryId: null);

  /// <param name="app">The engine.</param>
  /// <param name="launch">The token of this launch.</param>
  /// <param name="serveNetwork">Returns whether other devices may reach the engine under other hostnames right now.</param>
  /// <param name="isPairedDeviceToken">Validates a per-device credential token issued by pairing (returns false once revoked).</param>
  public static IApplicationBuilder UseRequestGuard(
      this IApplicationBuilder app,
      EngineLaunch launch,
      Func<bool> serveNetwork,
      Func<string?, bool>? isPairedDeviceToken) =>
      app.UseRequestGuard(launch, serveNetwork, isPairedDeviceToken, allowEdits: null, activeLibraryId: null);

  /// <param name="app">The engine.</param>
  /// <param name="launch">The token of this launch.</param>
  /// <param name="serveNetwork">Returns whether library sharing is enabled right now (enforced on remote viewers even over loopback gateway).</param>
  /// <param name="isPairedDeviceToken">Validates a per-device credential token (returns false once revoked).</param>
  /// <param name="allowEdits">Returns whether remote paired viewers are permitted to mutate this shared library.</param>
  /// <param name="activeLibraryId">Returns the active library identifier enforced against <c>X-Minnex-Gateway-Library</c>.</param>
  public static IApplicationBuilder UseRequestGuard(
      this IApplicationBuilder app,
      EngineLaunch launch,
      Func<bool> serveNetwork,
      Func<string?, bool>? isPairedDeviceToken,
      Func<bool>? allowEdits,
      Func<string?>? activeLibraryId) => app.Use(async (context, next) =>
  {
    var request = context.Request;
    var fromThisComputer = AppHosting.IsLoopback(context);
    var host = request.Host.Value ?? string.Empty;
    var networkServing = serveNetwork();
    if (!networkServing && !IsOwnHost(host, context.Connection.LocalPort))
    {
      await RefuseAsync(context, StatusCodes.Status421MisdirectedRequest, "invalid_host", "This engine answers only its own address.");
      return;
    }

    var api = request.Path.StartsWithSegments(ApiPrefix, StringComparison.OrdinalIgnoreCase);
    var open = request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase)
        || request.Path.Equals("/auth", StringComparison.OrdinalIgnoreCase)
        || ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            && (request.Path.Equals("/manifest.webmanifest", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/icon.svg", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/apple-touch-icon.png", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/icon-192.png", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/icon-512.png", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/pair", StringComparison.OrdinalIgnoreCase)
                || request.Path.Equals("/api/app/network/local-ca.mobileconfig", StringComparison.OrdinalIgnoreCase)));
    var keyed = context.Items.TryGetValue(AccessKey.PassedItem, out var carried);
    var authorization = request.Headers.Authorization.ToString();
    var bearerToken = authorization.StartsWith("Bearer ", StringComparison.Ordinal)
        ? authorization["Bearer ".Length..].Trim()
        : null;
    var pairedBearer = bearerToken is not null && isPairedDeviceToken?.Invoke(bearerToken) == true;
    var pairedCookie = !pairedBearer && isPairedDeviceToken?.Invoke(request.Cookies[NetworkDevicesService.DeviceCookieName]) == true;
    var localSession = fromThisComputer && launch.IsToken(request.Cookies[EngineLaunch.TokenCookie]);
    var paired = pairedBearer || pairedCookie;
    var hasGatewayHeaders = !StringValues.IsNullOrEmpty(request.Headers["X-Minnex-Gateway-Device"])
        || !StringValues.IsNullOrEmpty(request.Headers[AppHosting.ForwardedPrefixHeader])
        || !StringValues.IsNullOrEmpty(request.Headers["X-Forwarded-Host"])
        || !StringValues.IsNullOrEmpty(request.Headers["X-Forwarded-Proto"]);
    var gatewayForwarded = fromThisComputer
        && context.Request.PathBase.Equals(AppHosting.PhotosPathBase, StringComparison.Ordinal)
        && bearerToken is not null
        && launch.IsToken(bearerToken)
        && hasGatewayHeaders;
    var gatewayViewer = gatewayForwarded
        && !StringValues.IsNullOrEmpty(request.Headers["X-Minnex-Gateway-Device"]);
    var isRemoteViewer = (paired && !localSession && !keyed) || gatewayViewer;
    var changes = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method);

    launch.Used(page: !api && !open && request.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal));
    if (api)
    {
      if (bearerToken is null || (!launch.IsToken(bearerToken) && !pairedBearer))
      {
        await RefuseAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "Send the token of this launch as a bearer token. The app record names the token file.");
        return;
      }
    }
    else if (!open && !keyed && !paired && !localSession && !gatewayForwarded)
    {
      if (HttpMethods.IsGet(request.Method) && request.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal))
      {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(SignInPage);
        return;
      }

      await RefuseAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "Open Minnex Photos from its window, or run minnex-photos open.");
      return;
    }

    if (gatewayForwarded)
    {
      // Mandatory end-to-end HTTPS on gateway-forwarded traffic (plain HTTP sharing is retired).
      var rawProto = request.Headers["X-Forwarded-Proto"].ToString().Trim();
      if (!string.Equals(rawProto, "https", StringComparison.OrdinalIgnoreCase))
      {
        await RefuseAsync(context, StatusCodes.Status403Forbidden, "https_required", "Gateway requests require HTTPS.");
        return;
      }

      context.Items[GatewayForwardedItem] = true;
    }

    if (isRemoteViewer)
    {
      context.Items[PairedViewerOnlyItem] = true;

      // Dual-boundary enforcement: enforce live library sharing toggle even when Host is loopback 127.0.0.1:<port>.
      if (!networkServing)
      {
        await RefuseAsync(context, StatusCodes.Status403Forbidden, "library_sharing_disabled", "Library sharing is disabled on this computer.");
        return;
      }

      // Enforce library scoping when X-Minnex-Gateway-Library is provided by the gateway.
      if (gatewayViewer)
      {
        var requestedLibrary = request.Headers["X-Minnex-Gateway-Library"].ToString().Trim();
        if (requestedLibrary.Length > 0 && !string.Equals(requestedLibrary, "*", StringComparison.Ordinal))
        {
          var currentLibrary = activeLibraryId?.Invoke()?.Trim();
          if (string.IsNullOrEmpty(currentLibrary)
              || !string.Equals(requestedLibrary, currentLibrary, StringComparison.Ordinal))
          {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, "grant_missing", "This device is not authorized for the active photo library.");
            return;
          }
        }
      }

      // Strict 3-pass canonicalization + shared ZeroTrustPolicy host-admin check on both raw wire path and ASP.NET path.
      if (IsForbiddenHostAdminPath(context, request.Method))
      {
        await RefuseAsync(context, StatusCodes.Status403Forbidden, "device_scope_forbidden", "Host management actions must be performed on the host computer.");
        return;
      }

      // Dual-boundary mutation gates: require BOTH host allowEdits AND per-device edit grant mode.
      if (changes)
      {
        if (allowEdits?.Invoke() != true)
        {
          await RefuseAsync(context, StatusCodes.Status403Forbidden, "app_edit_disabled", "Remote edits are disabled for this shared library.");
          return;
        }

        if (gatewayViewer)
        {
          var grantMode = request.Headers["X-Minnex-Gateway-Grant-Mode"].ToString().Trim();
          if (!string.Equals(grantMode, "edit", StringComparison.OrdinalIgnoreCase))
          {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, "edit_grant_required", "This device has view-only access and cannot make changes.");
            return;
          }
        }
      }
    }

    var forwardedHost = gatewayForwarded ? request.Headers["X-Forwarded-Host"].ToString().Trim() : string.Empty;
    var forwardedOrigin = string.Empty;
    if (forwardedHost.Length > 0)
    {
      forwardedOrigin = $"https://{forwardedHost}";
      context.Items[GatewayForwardedHostItem] = forwardedHost;
      context.Items[GatewayForwardedOriginItem] = forwardedOrigin;
    }

    var origin = request.Headers.Origin;
    // A bearer key comes from a program: a page of another site cannot send it.
    if (StringValues.IsNullOrEmpty(origin)
        ? !api && !open && changes && carried as string != "bearer" && !pairedBearer
        : forwardedOrigin.Length > 0
            ? !origin.ToString().Equals(forwardedOrigin, StringComparison.OrdinalIgnoreCase)
            : !IsOwnOrigin(origin.ToString(), host, fromThisComputer && !keyed && !paired && !networkServing, request.IsHttps))
    {
      await RefuseAsync(context, StatusCodes.Status403Forbidden, "invalid_origin", "This request comes from another site.");
      return;
    }

    var hasBody = request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding");
    if (hasBody && request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
    {
      await RefuseAsync(context, StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "A request body must be application/json.");
      return;
    }

    await next();
  });

  private static bool IsOwnHost(string host, int port) =>
      host == $"127.0.0.1:{port}" || host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase);

  private static bool IsForbiddenHostAdminPath(HttpContext context, string method)
  {
    var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
    if (!string.IsNullOrEmpty(rawTarget))
    {
      var rawSubPath = ExtractRawSubPath(rawTarget, context.Request.PathBase.Value);
      if (CheckAdminPath("photos", method, rawSubPath))
      {
        return true;
      }
    }

    // Use ToUriComponent() so benign decoded literal '%' characters in Path (e.g. "100%-done")
    // are re-encoded as "%25" for Pass-0 wire validation while still catching rewritten Request.Path.
    var encodedPath = context.Request.Path.HasValue ? context.Request.Path.ToUriComponent() : "/";
    return CheckAdminPath("photos", method, encodedPath);
  }

  private static bool CheckAdminPath(string app, string method, string rawSubPath)
  {
    if (ZeroTrustPolicy.IsHostAdminPath(app, method, rawSubPath))
    {
      return true;
    }

    if (!ZeroTrustPolicy.TryNormalizeSubPath(rawSubPath, out var canonical))
    {
      return true;
    }

    var lower = canonical.ToLowerInvariant();
    return lower == "/auth"
        || lower.StartsWith("/auth/", StringComparison.Ordinal)
        || lower == "/api/v1"
        || lower.StartsWith("/api/v1/", StringComparison.Ordinal)
        || lower.StartsWith("/api/app/network/pair/", StringComparison.Ordinal)
        || lower == "/api/app/setup/check-location"
        || lower == "/api/app/setup/complete"
        || lower.StartsWith("/api/app/setup/features/", StringComparison.Ordinal)
        || lower == "/api/app/folders/look"
        || lower == "/api/app/discovery/scan"
        || lower.StartsWith("/api/app/discovery/scan/", StringComparison.Ordinal)
        || (lower.StartsWith("/api/app/imports/", StringComparison.Ordinal)
            && lower.EndsWith("/show-in-folder", StringComparison.Ordinal));
  }

  private static string ExtractRawSubPath(string rawTarget, string? pathBase)
  {
    var trimmed = rawTarget;
    var hash = trimmed.IndexOf('#');
    if (hash >= 0)
    {
      trimmed = trimmed[..hash];
    }

    var query = trimmed.IndexOf('?');
    var pathPart = query >= 0 ? trimmed[..query] : trimmed;
    if (!string.IsNullOrEmpty(pathBase)
        && pathPart.StartsWith(pathBase, StringComparison.OrdinalIgnoreCase)
        && (pathPart.Length == pathBase.Length || pathPart[pathBase.Length] == '/'))
    {
      var remainder = pathPart[pathBase.Length..];
      return remainder.Length == 0 ? "/" : remainder;
    }

    return pathPart;
  }

  private static bool IsOwnOrigin(string origin, string host, bool fromThisComputer, bool isHttps) =>
      fromThisComputer
          ? origin.Equals($"{(isHttps ? "https" : "http")}://{host}", StringComparison.OrdinalIgnoreCase)
          : origin.Equals($"http://{host}", StringComparison.OrdinalIgnoreCase)
              // Another device may reach a served library through a proxy with TLS.
              || origin.Equals($"https://{host}", StringComparison.OrdinalIgnoreCase);

  private static Task RefuseAsync(HttpContext context, int status, string code, string message)
  {
    context.Response.StatusCode = status;
    return context.Response.WriteAsJsonAsync(new { error = new { code, message } });
  }
}
