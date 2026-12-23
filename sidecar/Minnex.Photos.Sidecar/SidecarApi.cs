using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The response conventions every sidecar endpoint shares: trace and span ids, structured errors,
/// query parsing, sanitized metadata text and thumbnail cache files. Endpoint files use these so
/// that each feature maps its routes with one registration line.
/// </summary>
public static class SidecarApi
{
  /// <summary>The longest metadata text a response carries before it is cut.</summary>
  public const int MaximumMetadataTextLength = 16_384;

  public static string ResolveTraceId(HttpContext context) => ReadHeaderTraceId(context)
      ?? Activity.Current?.TraceId.ToString()
      ?? Guid.NewGuid().ToString("N");

  public static string ResolveSpanId(HttpContext context) => ReadHeaderSpanId(context)
      ?? Activity.Current?.SpanId.ToString()
      ?? Guid.NewGuid().ToString("N")[..16];

  public static string ReadTraceId(HttpContext context) => context.Items.TryGetValue("traceId", out var traceId)
      ? Convert.ToString(traceId, CultureInfo.InvariantCulture) ?? context.TraceIdentifier
      : ResolveTraceId(context);

  public static string ReadSpanId(HttpContext context) => context.Items.TryGetValue("spanId", out var spanId)
      ? Convert.ToString(spanId, CultureInfo.InvariantCulture) ?? context.TraceIdentifier
      : ResolveSpanId(context);

  public static IResult ErrorResult(HttpContext context, int statusCode, string code, string message, object? details = null) =>
      Results.Json(ErrorBody(context, code, message, details), statusCode: statusCode);

  public static async Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message, object? details = null)
  {
    context.Response.StatusCode = statusCode;
    await context.Response.WriteAsJsonAsync(ErrorBody(context, code, message, details));
  }

  public static object ErrorBody(HttpContext context, string code, string message, object? details = null) => new
  {
    error = new
    {
      code,
      message,
      details,
      traceId = ReadTraceId(context),
      spanId = ReadSpanId(context),
    },
  };

  public static int ParseIntQuery(HttpContext context, string name, int defaultValue)
  {
    var value = context.Request.Query[name].ToString();
    if (string.IsNullOrWhiteSpace(value))
    {
      return defaultValue;
    }

    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_query", $"Query parameter '{name}' must be an integer.");
    }

    return parsed;
  }

  public static long? ParseNullableLongQuery(HttpContext context, string name)
  {
    var value = context.Request.Query[name].ToString();
    if (string.IsNullOrWhiteSpace(value))
    {
      return null;
    }

    if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_query", $"Query parameter '{name}' must be an integer.");
    }

    return parsed;
  }

  /// <summary>A boolean query parameter: true, false, 1 or 0; the default when it is absent.</summary>
  public static bool ParseBoolQuery(HttpContext context, string name, bool defaultValue)
  {
    var value = context.Request.Query[name].ToString();
    return value switch
    {
      "" => defaultValue,
      "1" or "true" => true,
      "0" or "false" => false,
      _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_query", $"Query parameter '{name}' must be true or false."),
    };
  }

  /// <summary>
  /// The base prefix for links returned by API responses. Under a mounted subpath (such as "/photos"),
  /// returns that origin-relative path base so proxied browsers never receive backend loopback origins;
  /// at root, keeps the request's scheme and host.
  /// </summary>
  public static string RequestBaseUrl(HttpContext context)
  {
    if (context.Request.PathBase.HasValue)
    {
      return context.Request.PathBase.Value!;
    }

    return context.Request.Host.HasValue ? $"{context.Request.Scheme}://{context.Request.Host.Value}" : string.Empty;
  }

  public static string FormatSidecarUrl(Uri uri)
  {
    var host = IPAddress.TryParse(uri.Host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
        ? $"[{uri.Host}]"
        : uri.Host;
    return $"{uri.Scheme}://{host}:{uri.Port}";
  }

  /// <summary>The cache version of derived images: the digits of the time their tiers were generated.</summary>
  public static string CacheVersion(string generatedAt)
  {
    if (string.IsNullOrEmpty(generatedAt))
    {
      return string.Empty;
    }

    Span<char> digits = generatedAt.Length <= 64 ? stackalloc char[generatedAt.Length] : new char[generatedAt.Length];
    var count = 0;
    foreach (var ch in generatedAt)
    {
      if (char.IsAsciiDigit(ch))
      {
        digits[count++] = ch;
      }
    }

    return count == 0 ? string.Empty : new string(digits[..count]);
  }

  private const int DirectReadCacheFileMaxBytes = 256 * 1024;

  /// <summary>
  /// Serves a thumbnail cache file with a strong ETag from its content hash, or returns null when the
  /// file is gone or its row names a file outside the cache root. A URL that carries a cache version
  /// (v) always names the same bytes, so it may be kept for a year; any other URL revalidates. The
  /// file is opened so that a tier that is generated again can replace it meanwhile.
  /// </summary>
  public static IResult? CacheFile(HttpContext context, string cacheRoot, string filePath, string contentType, string? contentSha256)
  {
    if (!ThumbnailCacheRoot.Contains(cacheRoot, filePath))
    {
      return null;
    }

    var cacheControl = context.Request.Query.ContainsKey("v") ? "private, max-age=31536000, immutable" : "private, no-cache";
    var isReadMethod = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
    var ifNoneMatch = context.Request.Headers.IfNoneMatch;

    // Answer specific ETag revalidations on GET/HEAD before touching disk (avoids NTFS/Defender open overhead).
    if (contentSha256 is not null && isReadMethod && ifNoneMatch.Count > 0 && MatchesIfNoneMatch(ifNoneMatch, contentSha256, allowWildcard: false))
    {
      WriteCacheHeaders(context, cacheControl, contentSha256);
      return Results.StatusCode(StatusCodes.Status304NotModified);
    }

    FileStream stream;
    try
    {
      // Open once without FileOptions.Asynchronous so small cached thumbnails read directly from the OS page cache
      // without overlapped IOCP thread-pool hops on Windows, while larger files stream from the same open handle.
      stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      return null;
    }

    var transferStreamOwnership = false;
    try
    {
      // Handle wildcard If-None-Match: * consistently across HEAD, direct-read, and streamed paths once file existence is confirmed.
      if (isReadMethod && ifNoneMatch.Count > 0 && MatchesIfNoneMatch(ifNoneMatch, contentSha256, allowWildcard: true))
      {
        WriteCacheHeaders(context, cacheControl, contentSha256);
        return Results.StatusCode(StatusCodes.Status304NotModified);
      }

      var length = stream.Length;
      if (HttpMethods.IsHead(context.Request.Method))
      {
        WriteCacheHeaders(context, cacheControl, contentSha256);
        context.Response.ContentType = contentType;
        context.Response.ContentLength = length;
        return Results.StatusCode(StatusCodes.Status200OK);
      }

      if (length <= DirectReadCacheFileMaxBytes)
      {
        context.RequestAborted.ThrowIfCancellationRequested();
        var size = (int)length;
        if (size == 0)
        {
          WriteCacheHeaders(context, cacheControl, contentSha256);
          return Results.Bytes(Array.Empty<byte>(), contentType);
        }

        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        try
        {
          var offset = 0;
          while (offset < size)
          {
            var read = stream.Read(rented, offset, size - offset);
            if (read == 0)
            {
              break;
            }

            offset += read;
          }

          WriteCacheHeaders(context, cacheControl, contentSha256);
          return new PooledBytesResult(rented, offset, contentType);
        }
        catch
        {
          System.Buffers.ArrayPool<byte>.Shared.Return(rented);
          throw;
        }
      }

      WriteCacheHeaders(context, cacheControl, contentSha256);
      transferStreamOwnership = true;
      return Results.Stream(stream, contentType);
    }
    finally
    {
      if (!transferStreamOwnership)
      {
        stream.Dispose();
      }
    }
  }

  private static void WriteCacheHeaders(HttpContext context, string cacheControl, string? contentSha256)
  {
    context.Response.Headers.CacheControl = cacheControl;
    context.Response.Headers.XContentTypeOptions = "nosniff";
    if (contentSha256 is not null)
    {
      context.Response.Headers.ETag = string.Concat("\"", contentSha256, "\"");
    }
  }

  private static bool MatchesIfNoneMatch(Microsoft.Extensions.Primitives.StringValues headerValues, string? contentSha256, bool allowWildcard)
  {
    var target = contentSha256.AsSpan();
    foreach (var raw in headerValues)
    {
      if (string.IsNullOrWhiteSpace(raw))
      {
        continue;
      }

      var span = raw.AsSpan();
      while (!span.IsEmpty)
      {
        var comma = span.IndexOf(',');
        var token = (comma >= 0 ? span[..comma] : span).Trim();
        span = comma >= 0 ? span[(comma + 1)..] : ReadOnlySpan<char>.Empty;
        if (token.IsEmpty)
        {
          continue;
        }

        if (token.Length == 1 && token[0] == '*')
        {
          if (allowWildcard)
          {
            return true;
          }

          continue;
        }

        if (target.IsEmpty)
        {
          continue;
        }

        if (token.StartsWith("W/", StringComparison.Ordinal))
        {
          token = token[2..];
        }

        if (token.Length >= 2 && token[0] == '"' && token[^1] == '"' && token[1..^1].SequenceEqual(target))
        {
          return true;
        }
      }
    }

    return false;
  }

  private sealed class PooledBytesResult(byte[] buffer, int length, string contentType) : IResult
  {
    public async Task ExecuteAsync(HttpContext httpContext)
    {
      try
      {
        httpContext.Response.ContentType = contentType;
        httpContext.Response.ContentLength = length;
        await httpContext.Response.Body.WriteAsync(buffer.AsMemory(0, length), httpContext.RequestAborted);
      }
      finally
      {
        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
      }
    }
  }

  /// <summary>Metadata text as a response carries it: a path reduced to its file name, cut at <see cref="MaximumMetadataTextLength"/>.</summary>
  public static (string? Value, bool Truncated) BoundMetadataText(string? value, string valueType)
  {
    if (value is null)
    {
      return (null, false);
    }

    var sanitized = string.Equals(valueType, "path", StringComparison.Ordinal) ? SafeMetadataFileName(value) : value;
    return sanitized.Length <= MaximumMetadataTextLength
        ? (sanitized, false)
        : (sanitized[..MaximumMetadataTextLength], true);
  }

  /// <summary>The file name of a path; responses never carry an original path.</summary>
  public static string SafeMetadataFileName(string path)
  {
    var normalized = path.Replace('\\', '/');
    var separator = normalized.LastIndexOf('/');
    return separator < 0 ? normalized : normalized[(separator + 1)..];
  }

  private static string? ReadHeaderTraceId(HttpContext context)
  {
    if (context.Request.Headers.TryGetValue("x-trace-id", out var traceId) && !string.IsNullOrWhiteSpace(traceId))
    {
      return traceId.ToString();
    }

    if (context.Request.Headers.TryGetValue("traceparent", out var traceparent) && !string.IsNullOrWhiteSpace(traceparent))
    {
      return ReadTraceparentPart(traceparent.ToString(), 1, 32);
    }

    return Activity.Current?.TraceId.ToString();
  }

  private static string? ReadHeaderSpanId(HttpContext context)
  {
    if (context.Request.Headers.TryGetValue("x-span-id", out var spanId) && !string.IsNullOrWhiteSpace(spanId))
    {
      return spanId.ToString();
    }

    if (context.Request.Headers.TryGetValue("traceparent", out var traceparent) && !string.IsNullOrWhiteSpace(traceparent))
    {
      return ReadTraceparentPart(traceparent.ToString(), 2, 16);
    }

    return null;
  }

  private static string? ReadTraceparentPart(string traceparent, int index, int length)
  {
    var parts = traceparent.Split('-');
    return parts.Length >= 4 && parts[index].Length == length && parts[index].All(Uri.IsHexDigit) ? parts[index] : null;
  }
}
