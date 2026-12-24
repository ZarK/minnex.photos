// The engine as the app's host (AM20 Parts 1 and 2): it serves the app's files next to the API, so
// the desktop window and every browser load one app from one origin; it lets another computer in
// only with the access key; and it offers a browser of its own folders, since the source folders of
// a library served from a home server are that server's folders.

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace Minnex.Photos.Sidecar;

/// <summary>The key another computer must carry to reach the engine; loopback requests need none.</summary>
internal sealed class AccessKey
{
  public const string CookieName = "minnex_key";
  public const string QueryName = "key";
  /// <summary>The name of the key: in the credential store, and of the file an earlier engine kept it in.</summary>
  public const string FileName = "access-key";

  /// <summary>Marks a request that showed the access key, by the place it carried it.</summary>
  public const string PassedItem = "minnex.access-key";

  private readonly byte[] value;

  private AccessKey(string text)
  {
    Text = text;
    value = Encoding.UTF8.GetBytes(text);
  }

  /// <summary>The key as it appears in links and cookies.</summary>
  public string Text { get; }

  /// <summary>The name of the key in the credential store for the library in <paramref name="libraryFolder"/>.</summary>
  public static string StoreName(string libraryFolder) => CredentialStores.KeyName(libraryFolder, FileName);

  /// <summary>
  /// The key of the library in <paramref name="libraryFolder"/>, from the OS credential store; made on first use. A key
  /// an earlier engine kept in the "access-key" file of the library folder moves into the store, so the devices that
  /// have it keep working, and the file is removed: the library folder is backed up and may be synchronized.
  /// </summary>
  public static AccessKey LoadOrCreate(ICredentialStore store, string libraryFolder)
  {
    ArgumentNullException.ThrowIfNull(store);
    var name = StoreName(libraryFolder);
    if (store.Get(name) is { Length: >= 32 } stored)
    {
      RemoveOldFile(libraryFolder, stored);
      return new AccessKey(stored);
    }

    var oldFile = Path.Combine(libraryFolder, FileName);
    var text = File.Exists(oldFile) && File.ReadAllText(oldFile).Trim() is { Length: >= 32 } old
        ? old
        : NewText();
    store.Set(name, text);
    if (store.Get(name) != text)
    {
      throw new CredentialStoreException($"The {store.Name} did not keep the access key.");
    }

    RemoveOldFile(libraryFolder, text);
    return new AccessKey(text);
  }

  /// <summary>Replaces the key: every device must open the new link.</summary>
  public static AccessKey Renew(ICredentialStore store, string libraryFolder)
  {
    ArgumentNullException.ThrowIfNull(store);
    var text = NewText();
    store.Set(StoreName(libraryFolder), text);
    RemoveOldFile(libraryFolder, null);
    return new AccessKey(text);
  }

  /// <summary>The key in the store, or null when the library has none yet.</summary>
  public static AccessKey? Find(ICredentialStore store, string libraryFolder) =>
      store.Get(StoreName(libraryFolder)) is { Length: >= 32 } stored ? new AccessKey(stored) : null;

  private static string NewText() =>
      Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  /// <summary>Removes the old key file once the store holds its key (or any file, when <paramref name="kept"/> is null).</summary>
  private static void RemoveOldFile(string libraryFolder, string? kept)
  {
    var oldFile = Path.Combine(libraryFolder, FileName);
    try
    {
      if (File.Exists(oldFile) && (kept is null || File.ReadAllText(oldFile).Trim() == kept))
      {
        File.Delete(oldFile);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"The old access key file {oldFile} could not be removed: {ex.Message}");
    }
  }

  public bool Matches(string? candidate) =>
      candidate is not null && CryptographicOperations.FixedTimeEquals(value, Encoding.UTF8.GetBytes(candidate));
}

/// <summary>
/// The access key a running engine checks requests against: the key in the credential store, read again when it was
/// last read more than <see cref="RereadAfter"/> ago, so a key that <c>access-key renew</c> replaced stops working within
/// seconds, with every link and cookie that carries it, without a restart. When the store cannot be read, the key read
/// last stays.
/// </summary>
internal sealed class AccessKeySource
{
  public static readonly TimeSpan RereadAfter = TimeSpan.FromSeconds(5);

  private readonly ICredentialStore store;
  private readonly string libraryFolder;
  private readonly TimeSpan rereadAfter;
  private readonly Func<DateTimeOffset> clock;
  private readonly object gate = new();
  private AccessKey current;
  private DateTimeOffset readAt;

  public AccessKeySource(ICredentialStore store, string libraryFolder, AccessKey key, TimeSpan? rereadAfter = null, Func<DateTimeOffset>? clock = null)
  {
    this.store = store;
    this.libraryFolder = libraryFolder;
    this.rereadAfter = rereadAfter ?? RereadAfter;
    this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    current = key;
    readAt = this.clock();
  }

  /// <summary>The key now.</summary>
  public AccessKey Current
  {
    get
    {
      lock (gate)
      {
        var now = clock();
        if (now - readAt < rereadAfter)
        {
          return current;
        }

        readAt = now;
        try
        {
          if (AccessKey.Find(store, libraryFolder) is { } stored && stored.Text != current.Text)
          {
            current = stored;
            Console.WriteLine("The access key was renewed; the old key no longer opens the library.");
          }
        }
        catch (CredentialStoreException ex)
        {
          Console.Error.WriteLine($"The access key could not be read again from the {store.Name}; the key read before stays: {ex.Message}");
        }

        return current;
      }
    }
  }
}

internal static class AppHosting
{
  /// <summary>The policy sent with the app's pages: everything from the engine's own origin, no inline scripts.</summary>
  public const string ContentSecurityPolicy =
      "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' blob: data:; media-src 'self' blob:; " +
      "font-src 'self'; connect-src 'self'; worker-src 'self' blob:; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";

  /// <summary>The subpath where the gateway mounts Photos alongside other Minnex apps.</summary>
  public static readonly PathString PhotosPathBase = new("/photos");

  /// <summary>Header sent by a loopback gateway to declare the mounted prefix.</summary>
  public const string ForwardedPrefixHeader = "X-Forwarded-Prefix";

  /// <summary>The cookie and base-href path for the active mount: "/photos/" under the gateway, or "/" at root.</summary>
  public static string CookiePath(HttpContext context) =>
      context.Request.PathBase.Equals(PhotosPathBase, StringComparison.Ordinal) ? "/photos/" : "/";

  /// <summary>The app's static web root on disk: packaged <c>app/</c> beside the executable, or <c>apps/web/src</c> in a source checkout.</summary>
  public static string? FindAppRoot()
  {
    if (File.Exists(Path.Combine(AppContext.BaseDirectory, "app", "index.html")))
    {
      return Path.Combine(AppContext.BaseDirectory, "app");
    }

    for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
    {
      var candidate = Path.Combine(folder.FullName, "apps", "web", "src");
      if (File.Exists(Path.Combine(candidate, "index.html")))
      {
        return candidate;
      }
    }

    return null;
  }

  /// <summary>
  /// Supports running both at root ("/") and under the "/photos/" gateway subpath.
  /// Accepts X-Forwarded-Prefix only from loopback connections and only for "/photos";
  /// rejects non-loopback or unsupported forwarded prefixes loudly.
  /// </summary>
  public static IApplicationBuilder UseGatewayPathBase(this IApplicationBuilder app) => app.Use(async (context, next) =>
  {
    if (context.Request.Headers.TryGetValue(ForwardedPrefixHeader, out var forwarded))
    {
      if (!IsLoopback(context))
      {
        await SidecarApi.WriteErrorAsync(context, StatusCodes.Status403Forbidden, "invalid_forwarded_prefix", "Forwarded prefixes are accepted only from this computer.");
        return;
      }

      if (!TryNormalizeForwardedPrefix(forwarded, out var prefix))
      {
        await SidecarApi.WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_forwarded_prefix", "Unsupported forwarded prefix.");
        return;
      }

      context.Request.PathBase = prefix;
      if (context.Request.Path.StartsWithSegments(prefix, StringComparison.Ordinal, out var stripped))
      {
        context.Request.Path = stripped.HasValue ? stripped : new PathString("/");
      }
      else if (!context.Request.Path.HasValue)
      {
        context.Request.Path = new PathString("/");
      }

      await next();
      return;
    }

    if (context.Request.Path.Equals(PhotosPathBase, StringComparison.Ordinal)
        && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
    {
      context.Response.Redirect($"/photos/{context.Request.QueryString}");
      return;
    }

    if (context.Request.Path.StartsWithSegments(PhotosPathBase, StringComparison.Ordinal, out var remaining))
    {
      context.Request.PathBase = PhotosPathBase;
      context.Request.Path = remaining.HasValue ? remaining : new PathString("/");
    }

    await next();
  });

  internal static bool TryNormalizeForwardedPrefix(Microsoft.Extensions.Primitives.StringValues values, out PathString prefix)
  {
    prefix = PathString.Empty;
    if (values.Count != 1)
    {
      return false;
    }

    var raw = values[0];
    if (string.Equals(raw, "/photos", StringComparison.Ordinal) || string.Equals(raw, "/photos/", StringComparison.Ordinal))
    {
      prefix = PhotosPathBase;
      return true;
    }

    return false;
  }

  public static bool IsLoopback(HttpContext context)
  {
    var address = context.Connection.RemoteIpAddress;
    if (address is null)
    {
      // In-process test servers have no remote address.
      return true;
    }

    if (address.IsIPv4MappedToIPv6)
    {
      address = address.MapToIPv4();
    }

    return IPAddress.IsLoopback(address);
  }

  /// <summary>
  /// Refuses requests from other computers unless they carry <paramref name="key"/>: in the query
  /// once (which sets a cookie and drops the key from the address), in the cookie, or as a bearer
  /// token for API clients. Without a key (network serving off) they are refused outright.
  /// </summary>
  public static IApplicationBuilder UseAccessKey(this IApplicationBuilder app, AccessKey? key) => app.UseAccessKey(key is null ? null : () => key);

  /// <summary>As <see cref="UseAccessKey(IApplicationBuilder, AccessKey?)"/>, with the key read for each request (<see cref="AccessKeySource"/>).</summary>
  public static IApplicationBuilder UseAccessKey(this IApplicationBuilder app, Func<AccessKey>? currentKey) => app.Use(async (context, next) =>
  {
    var loopback = IsLoopback(context);
    if (loopback && currentKey is null)
    {
      await next();
      return;
    }

    if (currentKey is null)
    {
      await SidecarApi.WriteErrorAsync(context, StatusCodes.Status403Forbidden, "network_access_off", "This engine answers only its own computer.");
      return;
    }

    var key = currentKey();

    var fromQuery = context.Request.Query[AccessKey.QueryName].ToString();
    if (fromQuery.Length > 0 && key.Matches(fromQuery))
    {
      context.Items[AccessKey.PassedItem] = "query";
      context.Response.Cookies.Append(AccessKey.CookieName, key.Text, new CookieOptions
      {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Path = CookiePath(context),
        MaxAge = TimeSpan.FromDays(400),
        Secure = context.Request.IsHttps,
      });
      if (HttpMethods.IsGet(context.Request.Method))
      {
        var rest = context.Request.Query.Where(pair => pair.Key != AccessKey.QueryName)
            .SelectMany(pair => pair.Value.Select(value => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(value ?? string.Empty)}"));
        var query = string.Join('&', rest);
        context.Response.Redirect($"{context.Request.PathBase}{context.Request.Path}{(query.Length > 0 ? "?" + query : string.Empty)}");
        return;
      }

      await next();
      return;
    }

    var authorization = context.Request.Headers.Authorization.ToString();
    var bearer = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization["Bearer ".Length..].Trim() : null;
    if (key.Matches(context.Request.Cookies[AccessKey.CookieName]) || key.Matches(bearer))
    {
      context.Items[AccessKey.PassedItem] = key.Matches(bearer) ? "bearer" : "cookie";
      await next();
      return;
    }

    // A proxy on this computer makes every device look local: the key counts there too, and without it the request
    // guard asks for the cookie of the app.
    if (loopback)
    {
      await next();
      return;
    }

    await SidecarApi.WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "access_key_required", "Open the link with the access key on this device first.");
  });

  /// <summary>
  /// Serves the app's files from <paramref name="appRoot"/> for every path outside the API, with the
  /// content security policy on pages. The files are revalidated on each load (they change with the
  /// build), and paths without a file of their own get the app's page, so every view has an address.
  /// </summary>
  public static IApplicationBuilder UseApp(this IApplicationBuilder app, string appRoot)
  {
    var files = new PhysicalFileProvider(Path.GetFullPath(appRoot));
    var types = new FileExtensionContentTypeProvider();
    types.Mappings[".mjs"] = "text/javascript";
    types.Mappings[".js"] = "text/javascript";
    types.Mappings[".woff2"] = "font/woff2";
    types.Mappings[".png"] = "image/png";
    types.Mappings[".svg"] = "image/svg+xml";
    types.Mappings[".webmanifest"] = "application/manifest+json";
    app.Use(async (context, next) =>
    {
      var path = context.Request.Path;
      if (context.GetEndpoint() is null && IsAppPath(path) && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
      {
        var isRootIndex = path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase);
        var isSpaRoute = !isRootIndex && !Path.HasExtension(path.Value)
            && files.GetFileInfo(path.Value!.TrimEnd('/') + "/index.html") is not { Exists: true, IsDirectory: false };
        if (isRootIndex || isSpaRoute)
        {
          var index = files.GetFileInfo("/index.html");
          if (index is { Exists: true, IsDirectory: false })
          {
            string html;
            await using (var stream = index.CreateReadStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
              html = await reader.ReadToEndAsync(context.RequestAborted);
            }

            var bytes = Encoding.UTF8.GetBytes(InjectBaseHref(html, CookiePath(context)));
            var headers = context.Response.Headers;
            headers.CacheControl = "no-cache";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength = bytes.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
            {
              await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            }

            return;
          }
        }
      }

      await next();
    });
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions
    {
      FileProvider = files,
      ContentTypeProvider = types,
      OnPrepareResponse = prepared =>
      {
        var headers = prepared.Context.Response.Headers;
        headers.CacheControl = "no-cache";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        if (prepared.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
          headers.ContentSecurityPolicy = ContentSecurityPolicy;
        }
      },
    });
    return app;
  }

  internal static string InjectBaseHref(string html, string basePath)
  {
    var headIndex = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
    if (headIndex < 0)
    {
      return html;
    }

    var insertAt = headIndex + "<head>".Length;
    return string.Concat(html.AsSpan(0, insertAt), $"\n  <base href=\"{basePath}\">", html.AsSpan(insertAt));
  }

  private static bool IsAppPath(PathString path) =>
      !path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
      && !path.Equals("/health", StringComparison.OrdinalIgnoreCase)
      && !path.Equals("/auth", StringComparison.OrdinalIgnoreCase);

  /// <summary>Maps the folder browser of the engine's host: its roots, Home (~), and the folders inside one folder.</summary>
  public static IEndpointRouteBuilder MapHostFolders(this IEndpointRouteBuilder app)
  {
    app.MapMethods("/api/app/host/folders", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      var path = context.Request.Query["path"].ToString();
      var separator = Path.DirectorySeparatorChar.ToString();
      var platform = HostFolders.PlatformName();
      var home = HostFolders.HomePath();
      var systemChooser = NativeFolderPicker.Available && IsLoopback(context);

      // "~" opens the user's home folder directly without probing /Volumes or drive roots.
      if (string.Equals(path, "~", StringComparison.Ordinal))
      {
        path = home is not null && Directory.Exists(home) ? home : string.Empty;
      }

      if (string.IsNullOrWhiteSpace(path))
      {
        // The system's own folder chooser opens on the engine's computer: offered to a browser on that computer only.
        return Results.Json(new { path = (string?)null, parent = (string?)null, separator, home, platform, folders = HostFolders.Roots(), systemChooser });
      }

      var full = Path.GetFullPath(path);
      if (!Directory.Exists(full))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "folder_not_found", "That folder does not exist on the engine's computer.");
      }

      try
      {
        return Results.Json(new { path = full, parent = Directory.GetParent(full)?.FullName, separator, home, platform, folders = HostFolders.Inside(full), systemChooser });
      }
      catch (UnauthorizedAccessException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status403Forbidden, "folder_access_denied", "The engine may not read that folder.");
      }
    });
    return app;
  }
}

/// <summary>The folders of the engine's host that the folder browser lists.</summary>
internal static class HostFolders
{
  /// <summary>The most folders one listing returns.</summary>
  public const int MaxFolders = 5000;

  public sealed record Folder(string Name, string Path);

  /// <summary>The user's home directory on this host, or null when unavailable.</summary>
  public static string? HomePath()
  {
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    return string.IsNullOrWhiteSpace(home) ? null : home;
  }

  /// <summary>The host operating system identifier used for path validation in the web client.</summary>
  public static string PlatformName() =>
      OperatingSystem.IsWindows() ? "windows"
      : OperatingSystem.IsMacOS() ? "macos"
      : "linux";

  /// <summary>Where browsing starts: the drives on Windows; the root, home and mount folders elsewhere.</summary>
  public static IReadOnlyList<Folder> Roots()
  {
    if (OperatingSystem.IsWindows())
    {
      return DriveInfo.GetDrives()
          .Where(drive => drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network)
          .Select(drive => new Folder(string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.Name : $"{drive.VolumeLabel} ({drive.Name.TrimEnd('\\')})", drive.RootDirectory.FullName))
          .ToList();
    }

    var roots = new List<Folder>();
    if (HomePath() is { } home)
    {
      roots.Add(new Folder("Home", home));
    }
    foreach (var mounts in new[] { "/Volumes", "/media", "/mnt", "/srv" })
    {
      if (Directory.Exists(mounts))
      {
        roots.AddRange(Inside(mounts));
      }
    }

    roots.Add(new Folder("/", "/"));
    return roots;
  }

  /// <summary>The visible folders directly inside <paramref name="path"/>, by name.</summary>
  public static IReadOnlyList<Folder> Inside(string path) =>
      new DirectoryInfo(path)
          .EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
          .Where(folder => !folder.Name.StartsWith('.'))
          .OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
          .Take(MaxFolders)
          .Select(folder => new Folder(folder.Name, folder.FullName))
          .ToList();
}
