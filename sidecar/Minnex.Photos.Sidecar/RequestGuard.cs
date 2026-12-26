// The request checks of the surfaces contract, in its order: Host, token, Origin, content type. They stop DNS
// rebinding, and a page of another site or another local app from using the engine.

using Microsoft.Extensions.Primitives;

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
      app.UseRequestGuard(launch, () => serveNetwork, isPairedDeviceToken: null);

  /// <param name="app">The engine.</param>
  /// <param name="launch">The token of this launch.</param>
  /// <param name="serveNetwork">Returns whether other devices may reach the engine under other hostnames right now.</param>
  /// <param name="isPairedDeviceToken">Validates a per-device credential token issued by pairing (returns false once revoked).</param>
  public static IApplicationBuilder UseRequestGuard(
      this IApplicationBuilder app,
      EngineLaunch launch,
      Func<bool> serveNetwork,
      Func<string?, bool>? isPairedDeviceToken) => app.Use(async (context, next) =>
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
    var isPairRedeem = HttpMethods.IsPost(request.Method)
        && request.Path.Equals("/api/app/network/pair/redeem", StringComparison.OrdinalIgnoreCase);
    var open = request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase)
        || request.Path.Equals("/auth", StringComparison.OrdinalIgnoreCase)
        || isPairRedeem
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
    var gatewayForwarded = fromThisComputer
        && context.Request.PathBase.Equals(AppHosting.PhotosPathBase, StringComparison.Ordinal)
        && bearerToken is not null
        && launch.IsToken(bearerToken);
    var gatewayViewer = gatewayForwarded
        && !StringValues.IsNullOrEmpty(request.Headers["X-Minnex-Gateway-Device"]);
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
      context.Items[GatewayForwardedItem] = true;
    }

    if ((paired && !localSession && !keyed) || gatewayViewer)
    {
      context.Items[PairedViewerOnlyItem] = true;
      if (IsHostAdminPath(request.Method, request.Path))
      {
        await RefuseAsync(context, StatusCodes.Status403Forbidden, "device_scope_forbidden", "Host management actions must be performed on the host computer.");
        return;
      }
    }

    var forwardedHost = gatewayForwarded ? request.Headers["X-Forwarded-Host"].ToString().Trim() : string.Empty;
    var forwardedOrigin = string.Empty;
    if (forwardedHost.Length > 0)
    {
      var forwardedProto = string.Equals(request.Headers["X-Forwarded-Proto"].ToString().Trim(), "http", StringComparison.OrdinalIgnoreCase)
          ? "http"
          : "https";
      forwardedOrigin = $"{forwardedProto}://{forwardedHost}";
      context.Items[GatewayForwardedHostItem] = forwardedHost;
      context.Items[GatewayForwardedOriginItem] = forwardedOrigin;
    }

    var origin = request.Headers.Origin;
    var changes = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method);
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

  private static bool IsHostAdminPath(string method, PathString path) =>
      path.Equals("/api/app/runtime/shutdown", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/host", StringComparison.OrdinalIgnoreCase)
      || (path.StartsWithSegments("/api/app/apps", StringComparison.OrdinalIgnoreCase)
          && ((!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
              || !path.Equals("/api/app/apps", StringComparison.OrdinalIgnoreCase)))
      || (path.StartsWithSegments("/api/app/library-folders", StringComparison.OrdinalIgnoreCase)
          && ((!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
              || !path.Equals("/api/app/library-folders", StringComparison.OrdinalIgnoreCase)))
      || path.Equals("/api/app/setup/locations", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/setup/backends", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/setup/functions", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/setup/routes", StringComparison.OrdinalIgnoreCase)
      || path.Equals("/api/app/network/access", StringComparison.OrdinalIgnoreCase)
      || path.Equals("/api/app/network/computer-name", StringComparison.OrdinalIgnoreCase)
      || path.Equals("/api/app/network/pair", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/network/devices", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/network/nodes", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/network/compute", StringComparison.OrdinalIgnoreCase)
      || path.StartsWithSegments("/api/app/about/updates", StringComparison.OrdinalIgnoreCase);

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
