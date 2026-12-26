using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Discovers installed Minnex user apps from the shared Minnex apps folder and exchanges one-time
/// loopback authentication codes so the local user can switch between running Minnex apps cleanly.
/// </summary>
internal static partial class InstalledAppsEndpoints
{
  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };
  private static readonly TimeSpan AuthCodeExchangeTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan AuthCodeConnectTimeout = TimeSpan.FromSeconds(3);

  [GeneratedRegex("^[a-z][a-z0-9]*$")]
  private static partial Regex AppFileStemPattern();

  [GeneratedRegex(@"^http://(?:127\.0\.0\.1|localhost):[0-9]{1,5}$", RegexOptions.IgnoreCase)]
  private static partial Regex LoopbackHttpOriginPattern();

  internal sealed record InstalledAppDto(
      string Id,
      string Name,
      string Version,
      bool Running,
      bool Current,
      string GatewayPath,
      bool CanOpenLocally);

  internal static IEndpointRouteBuilder MapInstalledAppsEndpoints(
      this IEndpointRouteBuilder app,
      Func<string> appsDirProvider,
      Func<string?>? computerNameProvider = null,
      Func<HttpMessageHandler>? httpHandlerFactory = null)
  {
    ArgumentNullException.ThrowIfNull(appsDirProvider);

    app.MapMethods("/api/app/apps", ReadMethods, (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var viaGateway = IsGatewayRequest(context);
      var remoteViewer = context.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem);
      var appsDir = appsDirProvider();
      var apps = DiscoverApps(appsDir, viaGateway, remoteViewer);
      var computerName = computerNameProvider?.Invoke();
      if (string.IsNullOrWhiteSpace(computerName))
      {
        computerName = null;
      }

      return Results.Json(new
      {
        currentApp = LibraryLocation.AppId,
        viaGateway,
        remoteViewer,
        computerName,
        apps = apps.Select(item => new
        {
          id = item.Id,
          name = item.Name,
          version = item.Version,
          running = item.Running,
          current = item.Current,
          gatewayPath = item.GatewayPath,
          canOpenLocally = item.CanOpenLocally,
        }),
      });
    });

    app.MapPost("/api/app/apps/{id}/open", async (string id, HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      if (context.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem) || !AppHosting.IsLoopback(context))
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status403Forbidden,
            "device_scope_forbidden",
            "Host management actions must be performed on the host computer.");
      }

      if (!IsSwitchTargetAppId(id))
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status400BadRequest,
            "invalid_app_id",
            "Choose another installed Minnex app to open.");
      }

      var appsDir = appsDirProvider();
      var fallbackName = DefaultDisplayName(id);
      AppRecord? record;
      try
      {
        record = AppRecord.Read(id, appsDir);
      }
      catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status503ServiceUnavailable,
            "app_not_running",
            $"{fallbackName} is not currently running on this computer.");
      }

      if (record is null)
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status503ServiceUnavailable,
            "app_not_running",
            $"{fallbackName} is not installed or not currently running on this computer.");
      }

      if (!string.Equals(record.Kind, "app", StringComparison.Ordinal))
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status400BadRequest,
            "invalid_app_id",
            "Choose another installed Minnex app to open.");
      }

      var displayName = string.IsNullOrWhiteSpace(record.Name) ? fallbackName : record.Name.Trim();
      if (record.Running is not { } running || !MinnexStorage.ProcessCanHaveWritten(running.Pid, running.StartedAt))
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status503ServiceUnavailable,
            "app_not_running",
            $"{displayName} is installed but not currently running.");
      }

      if (!TryValidateLoopbackHttpUrl(running.Url, out var targetBaseUri))
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status503ServiceUnavailable,
            "app_not_running",
            $"{displayName} is not reachable on this computer.");
      }

      var token = await TryReadTokenAsync(running.TokenFile, context.RequestAborted).ConfigureAwait(false);
      if (string.IsNullOrEmpty(token))
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status503ServiceUnavailable,
            "app_not_running",
            $"{displayName} is not currently running on this computer.");
      }

      var code = await ExchangeAuthCodeAsync(targetBaseUri, token, httpHandlerFactory, context.RequestAborted).ConfigureAwait(false);
      if (string.IsNullOrEmpty(code))
      {
        return SidecarApi.ErrorResult(
            context,
            StatusCodes.Status503ServiceUnavailable,
            "app_not_running",
            $"{displayName} is not currently running on this computer.");
      }

      var origin = targetBaseUri.GetLeftPart(UriPartial.Authority);
      return Results.Json(new
      {
        url = $"{origin}/auth?code={Uri.EscapeDataString(code)}",
      });
    });

    return app;
  }

  internal static bool IsGatewayRequest(HttpContext context) =>
      context.Items.ContainsKey(RequestGuard.GatewayForwardedItem)
      || context.Request.PathBase.Equals(AppHosting.PhotosPathBase, StringComparison.Ordinal);

  internal static bool IsSwitchTargetAppId(string? id) =>
      !string.IsNullOrWhiteSpace(id)
      && MinnexApps.IsAppId(id)
      && !string.Equals(id, LibraryLocation.AppId, StringComparison.Ordinal)
      && !IsServiceId(id);

  private static bool IsServiceId(string id) =>
      string.Equals(id, "node", StringComparison.Ordinal)
      || string.Equals(id, "user", StringComparison.Ordinal);

  internal static IReadOnlyList<InstalledAppDto> DiscoverApps(string? appsDir, bool viaGateway, bool remoteViewer)
  {
    var byId = new Dictionary<string, InstalledAppDto>(StringComparer.Ordinal);
    if (!string.IsNullOrWhiteSpace(appsDir) && Directory.Exists(appsDir))
    {
      IEnumerable<string> files;
      try
      {
        files = Directory.EnumerateFiles(appsDir, "*.json");
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        files = [];
      }

      foreach (var file in files)
      {
        var stem = Path.GetFileNameWithoutExtension(file);
        if (string.IsNullOrEmpty(stem) || !AppFileStemPattern().IsMatch(stem) || IsServiceId(stem))
        {
          continue;
        }

        AppRecord? record;
        try
        {
          record = AppRecord.Read(stem, appsDir);
        }
        catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
        {
          continue;
        }

        if (record is null || !string.Equals(record.Kind, "app", StringComparison.Ordinal) || IsServiceId(record.App))
        {
          continue;
        }

        var current = string.Equals(record.App, LibraryLocation.AppId, StringComparison.Ordinal);
        var running = current || (record.Running is { } run && MinnexStorage.ProcessCanHaveWritten(run.Pid, run.StartedAt));
        var canOpenLocally = !remoteViewer
            && !viaGateway
            && !current
            && running
            && HasValidLocalHttpEndpoint(record.Running);
        var name = string.IsNullOrWhiteSpace(record.Name) ? DefaultDisplayName(record.App) : record.Name.Trim();
        var version = string.IsNullOrWhiteSpace(record.Version)
            ? (current ? EngineLaunch.Version : string.Empty)
            : record.Version.Trim();

        byId[record.App] = new InstalledAppDto(
            Id: record.App,
            Name: name,
            Version: version,
            Running: running,
            Current: current,
            GatewayPath: $"/{record.App}/",
            CanOpenLocally: canOpenLocally);
      }
    }

    if (!byId.ContainsKey(LibraryLocation.AppId))
    {
      byId[LibraryLocation.AppId] = new InstalledAppDto(
          Id: LibraryLocation.AppId,
          Name: "Minnex Photos",
          Version: EngineLaunch.Version,
          Running: true,
          Current: true,
          GatewayPath: $"/{LibraryLocation.AppId}/",
          CanOpenLocally: false);
    }

    return byId.Values
        .OrderBy(item => SortRank(item.Id))
        .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(item => item.Id, StringComparer.Ordinal)
        .ToArray();
  }

  private static int SortRank(string id) => id switch
  {
    "photos" => 0,
    "study" => 1,
    _ => 2,
  };

  internal static bool TryValidateLoopbackHttpUrl(string? rawUrl, out Uri uri)
  {
    uri = null!;
    var trimmed = rawUrl?.Trim();
    if (string.IsNullOrEmpty(trimmed)
        || !LoopbackHttpOriginPattern().IsMatch(trimmed)
        || !Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
    {
      return false;
    }

    if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    if (!string.Equals(parsed.Host, "127.0.0.1", StringComparison.Ordinal)
        && !string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    if (parsed.Port < 1 || parsed.Port > 65535)
    {
      return false;
    }

    if (!string.IsNullOrEmpty(parsed.UserInfo)
        || !string.Equals(parsed.AbsolutePath, "/", StringComparison.Ordinal)
        || !string.IsNullOrEmpty(parsed.Query)
        || !string.IsNullOrEmpty(parsed.Fragment))
    {
      return false;
    }

    uri = parsed;
    return true;
  }

  private static bool HasValidLocalHttpEndpoint(RunningInfo? running)
  {
    if (running is null || !TryValidateLoopbackHttpUrl(running.Url, out _))
    {
      return false;
    }

    if (string.IsNullOrWhiteSpace(running.TokenFile) || !Path.IsPathFullyQualified(running.TokenFile))
    {
      return false;
    }

    try
    {
      return File.Exists(running.TokenFile);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  private static async Task<string?> TryReadTokenAsync(string? tokenFile, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(tokenFile) || !Path.IsPathFullyQualified(tokenFile))
    {
      return null;
    }

    try
    {
      if (!File.Exists(tokenFile))
      {
        return null;
      }

      var token = (await File.ReadAllTextAsync(tokenFile, cancellationToken).ConfigureAwait(false)).Trim();
      return token.Length > 0 ? token : null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static async Task<string?> ExchangeAuthCodeAsync(
      Uri targetBaseUri,
      string token,
      Func<HttpMessageHandler>? httpHandlerFactory,
      CancellationToken cancellationToken)
  {
    using var handler = httpHandlerFactory?.Invoke() ?? new SocketsHttpHandler
    {
      UseProxy = false,
      AllowAutoRedirect = false,
      ConnectTimeout = AuthCodeConnectTimeout,
    };
    using var client = new HttpClient(handler, disposeHandler: false)
    {
      Timeout = AuthCodeExchangeTimeout,
    };
    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(targetBaseUri, "/api/v1/auth/code"));
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

    try
    {
      using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        return null;
      }

      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (string.IsNullOrWhiteSpace(text))
      {
        return null;
      }

      using var doc = JsonDocument.Parse(text);
      if (doc.RootElement.ValueKind != JsonValueKind.Object
          || !doc.RootElement.TryGetProperty("code", out var codeElement)
          || codeElement.ValueKind != JsonValueKind.String)
      {
        return null;
      }

      var code = codeElement.GetString()?.Trim();
      return string.IsNullOrEmpty(code) ? null : code;
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
    {
      return null;
    }
  }

  private static string DefaultDisplayName(string id)
  {
    if (MinnexApps.Folders.TryGetValue(id, out var folder) && !string.IsNullOrWhiteSpace(folder))
    {
      return $"Minnex {folder}";
    }

    return $"Minnex {char.ToUpperInvariant(id[0])}{id[1..]}";
  }
}
