using System.IO.Pipes;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;

namespace Minnex.Photos.Sidecar;

/// <summary>What Minnex.Node answered to a job call: the job, or why there is none.</summary>
internal sealed record NodeJobAnswer(int Status, JsonObject? Job, string? Problem);

/// <summary>
/// The job calls of Minnex.Node, read as plain JSON over the pipe, socket or URL where Node listens. A job that failed
/// is an answer like any other, whatever the shape of its error, and an answer that is not a job says so in
/// <see cref="NodeJobAnswer.Problem"/>. Only a call that does not get through throws.
/// </summary>
internal sealed class NodeJobs : IDisposable
{
  private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

  private readonly HttpClient http;

  public NodeJobs(NodeEndpoint endpoint, TimeSpan? timeout = null)
  {
    http = CreateHttpClient(endpoint, timeout);
  }

  /// <summary>Creates an <see cref="HttpClient"/> talking to a Minnex.Node pipe, Unix socket, or HTTP URL with its Bearer token.</summary>
  internal static HttpClient CreateHttpClient(NodeEndpoint endpoint, TimeSpan? timeout = null)
  {
    ArgumentNullException.ThrowIfNull(endpoint);
    var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
    if (endpoint.Socket is { } socket)
    {
      handler.ConnectCallback = (_, cancellationToken) => ConnectAsync(socket, cancellationToken);
    }

    var client = new HttpClient(handler) { BaseAddress = endpoint.Url ?? new Uri("http://localhost"), Timeout = timeout ?? TimeSpan.FromSeconds(60) };
    if (endpoint.Token is { } token)
    {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    return client;
  }

  public Task<NodeJobAnswer> CreateAsync(JsonObject request, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(request);
    var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
    return SendAsync(HttpMethod.Post, "/v1/jobs", content, cancellationToken);
  }

  public Task<NodeJobAnswer> GetAsync(string id, CancellationToken cancellationToken) =>
      SendAsync(HttpMethod.Get, $"/v1/jobs/{Uri.EscapeDataString(id)}", null, cancellationToken);

  public Task<NodeJobAnswer> DeleteAsync(string id, CancellationToken cancellationToken) =>
      SendAsync(HttpMethod.Delete, $"/v1/jobs/{Uri.EscapeDataString(id)}", null, cancellationToken);

  /// <summary>
  /// The message of an error, or its code when it has no message; null when there is none. An error is read as
  /// <c>{"code","message"}</c> and as <c>{"error":{"code","message"}}</c>.
  /// </summary>
  public static string? ErrorMessage(JsonNode? error)
  {
    if (error is not JsonObject body)
    {
      return Text(error);
    }

    if (body["error"] is JsonObject inner)
    {
      body = inner;
    }

    return Text(body["message"]) ?? Text(body["code"]) ?? Text(body["error"]);
  }

  /// <summary>The text of a JSON string; null for anything else.</summary>
  public static string? Text(JsonNode? node) =>
      node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

  public void Dispose() => http.Dispose();

  private async Task<NodeJobAnswer> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
  {
    using var request = new HttpRequestMessage(method, path) { Content = content };
    request.Headers.Accept.ParseAdd("application/json");
    using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    var status = (int)response.StatusCode;
    var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    JsonObject? body = null;
    try
    {
      body = JsonNode.Parse(text) as JsonObject;
    }
    catch (JsonException)
    {
    }

    if (response.IsSuccessStatusCode && body?["job"] is JsonObject job)
    {
      return new NodeJobAnswer(status, job, null);
    }

    return new NodeJobAnswer(status, null, ErrorMessage(body?["error"]) ?? $"the answer had status {status} and no job");
  }

  /// <summary>Opens the named pipe (Windows) or the Unix socket where Node listens.</summary>
  private static async ValueTask<Stream> ConnectAsync(string socket, CancellationToken cancellationToken)
  {
    const string pipePrefix = @"\\.\pipe\";
    if (socket.StartsWith(pipePrefix, StringComparison.Ordinal))
    {
      var pipe = new NamedPipeClientStream(".", socket[pipePrefix.Length..], PipeDirection.InOut, PipeOptions.Asynchronous);
      try
      {
        await pipe.ConnectAsync(ConnectTimeout, cancellationToken).ConfigureAwait(false);
        return pipe;
      }
      catch (TimeoutException ex)
      {
        await pipe.DisposeAsync().ConfigureAwait(false);
        throw new IOException("The pipe of Minnex Node does not answer.", ex);
      }
      catch
      {
        await pipe.DisposeAsync().ConfigureAwait(false);
        throw;
      }
    }

    var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    try
    {
      await unix.ConnectAsync(new UnixDomainSocketEndPoint(socket), cancellationToken).ConfigureAwait(false);
      return new NetworkStream(unix, ownsSocket: true);
    }
    catch
    {
      unix.Dispose();
      throw;
    }
  }
}
