using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.User.Client;

namespace Minnex.Photos.Sidecar.Studio;

/// <summary>
/// The photo tools of Minnex Studio over its API (<c>studio.photos.status</c>, <c>submit</c>, <c>get</c>, <c>cancel</c>,
/// and <c>POST /api/v1/uploads</c> and the output files for the bytes): loopback HTTP on the URL of its app record, with
/// the token of its token file. Bytes go by upload and come back from the output's address; Studio never reads a path of
/// Photos. A refusal keeps the time Studio asked to wait (<c>Retry-After</c>, <see cref="RetryAfter"/>).
/// </summary>
public sealed class StudioApi : HubApi
{
  public const string App = "studio";

  private const string RetryAfterKey = "studio.retryAfter";

  private static readonly TimeSpan UploadTime = TimeSpan.FromMinutes(5);
  private static readonly TimeSpan DownloadTime = TimeSpan.FromMinutes(10);

  private readonly object rawGate = new();
  private readonly TimeSpan callTime;
  private HttpClient? raw;

  public StudioApi(NodeEndpoint endpoint, HubApiOptions? options = null) : base(App, endpoint, options)
  {
    callTime = options?.Timeout ?? TimeSpan.FromSeconds(30);
  }

  /// <summary>How long Studio asked to wait before the call is made again, when it said.</summary>
  public static TimeSpan? RetryAfter(HubApiException ex) => ex.Data[RetryAfterKey] as TimeSpan?;

  /// <summary>Which tools are ready, and why the others are not.</summary>
  public Task<JsonObject> StatusAsync(CancellationToken cancellationToken) => CallAsync("status", new JsonObject(), cancellationToken);

  /// <summary>Sends a picture for a later call; answers its upload id.</summary>
  public async Task<string> UploadAsync(byte[] data, string mediaType, CancellationToken cancellationToken)
  {
    var client = Http();
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads")
    {
      Content = new ByteArrayContent(data),
      Version = client.DefaultRequestVersion,
      VersionPolicy = client.DefaultVersionPolicy,
    };
    request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(UploadTime);
    using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
    var answer = await ReadAsync(response, timeout.Token).ConfigureAwait(false);
    return answer?["upload"]?["id"] is JsonValue id && id.GetValueKind() == JsonValueKind.String
        ? id.GetValue<string>()
        : throw new HubApiException(200, "rejected", "Minnex Studio answered the upload with no id.");
  }

  /// <summary>Starts a job. <paramref name="body"/> is the submit of the contract; its <c>idempotencyKey</c> makes a repeat the first job.</summary>
  public async Task<JsonObject> SubmitAsync(JsonObject body, CancellationToken cancellationToken) =>
      JobOf(await CallAsync("submit", body, cancellationToken).ConfigureAwait(false), "submit");

  /// <summary>A job as Studio holds it; null when Studio has none by that id (it restarted, or removed the job an hour after it ended).</summary>
  public async Task<JsonObject?> GetAsync(string job, CancellationToken cancellationToken)
  {
    try
    {
      return JobOf(await CallAsync("get", new JsonObject { ["job"] = job }, cancellationToken).ConfigureAwait(false), "get");
    }
    catch (HubApiException ex) when (ex.Status == 404)
    {
      return null;
    }
  }

  /// <summary>Cancels a job that has not ended; a job that has ended stays as it is.</summary>
  public async Task<JsonObject?> CancelAsync(string job, CancellationToken cancellationToken)
  {
    try
    {
      return JobOf(await CallAsync("cancel", new JsonObject { ["job"] = job }, cancellationToken).ConfigureAwait(false), "cancel");
    }
    catch (HubApiException ex) when (ex.Status == 404)
    {
      return null;
    }
  }

  /// <summary>
  /// Writes an output file from its address to <paramref name="path"/> as it arrives, and hashes it on the way; answers
  /// its length and SHA-256. A file over <paramref name="mostBytes"/> is refused (413); one Studio no longer holds is 404.
  /// </summary>
  public async Task<(long Bytes, string Sha256)> DownloadToAsync(string url, string path, long mostBytes, CancellationToken cancellationToken)
  {
    if (!url.StartsWith("/api/v1/files/", StringComparison.Ordinal))
    {
      throw new HubApiException(200, "rejected", "Minnex Studio named a file outside its own files.");
    }

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(DownloadTime);
    using var response = await Http().GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
    if (!response.IsSuccessStatusCode)
    {
      await ReadAsync(response, timeout.Token).ConfigureAwait(false);
      throw Refusal(response, (int)response.StatusCode, "rejected", $"Minnex Studio answered with status {(int)response.StatusCode}.");
    }

    if (response.Content.Headers.ContentLength > mostBytes)
    {
      throw new HubApiException(413, "too_large", "The result is larger than Photos takes.");
    }

    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
    var buffer = new byte[81920];
    long length = 0;
    int read;
    while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
    {
      length += read;
      if (length > mostBytes)
      {
        throw new HubApiException(413, "too_large", "The result is larger than Photos takes.");
      }

      hash.AppendData(buffer, 0, read);
      await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
    }

    await file.FlushAsync(timeout.Token).ConfigureAwait(false);
    return (length, Convert.ToHexStringLower(hash.GetHashAndReset()));
  }

  /// <summary>Closes the connections, also the one for the bytes.</summary>
  public new void Dispose()
  {
    lock (rawGate)
    {
      raw?.Dispose();
      raw = null;
    }

    base.Dispose();
  }

  /// <summary>One call of the contract on the client for this endpoint, in at most the call time.</summary>
  private async Task<JsonObject> CallAsync(string capability, JsonObject input, CancellationToken cancellationToken)
  {
    var client = Http();
    using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/studio.photos.{capability}")
    {
      Content = new StringContent(input.ToJsonString(UserClientJson.Options), Encoding.UTF8, "application/json"),
      Version = client.DefaultRequestVersion,
      VersionPolicy = client.DefaultVersionPolicy,
    };
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(callTime);
    using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
    return await ReadAsync(response, timeout.Token).ConfigureAwait(false) as JsonObject
        ?? throw new HubApiException(200, "rejected", $"Minnex Studio answered studio.photos.{capability} with no object.");
  }

  private static JsonObject JobOf(JsonObject answer, string capability) =>
      answer["job"] as JsonObject ?? throw new HubApiException(200, "rejected", $"Minnex Studio answered studio.photos.{capability} with no job.");

  /// <summary>The client for this endpoint; the endpoint of a client never changes (a Studio that started again has a new client).</summary>
  private HttpClient Http()
  {
    lock (rawGate)
    {
      if (raw is null)
      {
        var handler = new SocketsHttpHandler
        {
          UseProxy = false,
          AllowAutoRedirect = false,
          EnableMultipleHttp2Connections = true,
        };
        raw = new HttpClient(handler)
        {
          BaseAddress = Endpoint.Url,
          Timeout = Timeout.InfiniteTimeSpan,
          DefaultRequestVersion = HttpVersion.Version20,
          DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        raw.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Endpoint.Token);
        raw.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      }

      return raw;
    }
  }

  /// <summary>The JSON of an answer; a status other than 200 is the error body of contracts/surfaces.md.</summary>
  private static async Task<JsonNode?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
  {
    var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    var status = (int)response.StatusCode;
    JsonNode? value;
    try
    {
      value = text.Length == 0 ? null : JsonNode.Parse(text);
    }
    catch (JsonException)
    {
      throw Refusal(response, status, status >= 500 ? "internal" : "rejected", $"Minnex Studio answered with status {status} and a body that is not JSON.");
    }

    if (response.IsSuccessStatusCode)
    {
      return value;
    }

    var error = value?["error"];
    if (error?["code"]?.GetValueKind() == JsonValueKind.String && error["message"]?.GetValueKind() == JsonValueKind.String)
    {
      throw Refusal(response, status, (string)error["code"]!, (string)error["message"]!, Text(error["field"]), Text(error["hint"]));
    }

    throw Refusal(response, status, status >= 500 ? "internal" : "rejected", $"Minnex Studio answered with status {status}.");
  }

  private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

  /// <summary>A refusal of Studio, with the wait it asked for.</summary>
  private static HubApiException Refusal(HttpResponseMessage response, int status, string code, string message, string? field = null, string? hint = null)
  {
    var refusal = new HubApiException(status, code, message, field, hint);
    var wait = response.Headers.RetryAfter is { } after
        ? after.Delta ?? (after.Date is { } date ? date - DateTimeOffset.UtcNow : null)
        : null;
    if (wait is { } delay && delay > TimeSpan.Zero)
    {
      refusal.Data[RetryAfterKey] = delay;
    }

    return refusal;
  }
}
