using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Verifies NFR-43: requests ended early by the caller (aborted mid-work or cut mid-body) or by
/// engine shutdown write no "Unhandled sidecar runtime error" line and send no response, while
/// internal faults and non-aborted cancellations continue to log and return error responses.
/// </summary>
internal static class RequestCancellationTests
{
  public static async Task RunAsync(string repoRoot)
  {
    await MiddlewareHandlesCallerAbortsAndInternalFaultsAsync();
    await LiveSidecarAddPhotosLookAbortWritesNoUnhandledErrorAsync(repoRoot);
    Console.WriteLine("Request cancellation tests passed.");
  }

  private static async Task MiddlewareHandlesCallerAbortsAndInternalFaultsAsync()
  {
    var errors = new ConcurrentQueue<string>();
    var lookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var lookExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cutBodyExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cutBodyFinExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var stoppingSource = new CancellationTokenSource();

    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    await using var app = builder.Build();

    var innerMiddleware = SidecarRequestErrors.Middleware(
        stoppingSource.Token,
        (context, ex) =>
        {
          context.Response.StatusCode = StatusCodes.Status500InternalServerError;
          return context.Response.WriteAsJsonAsync(new { error = new { code = "INTERNAL_ERROR", message = ex.Message } });
        },
        errors.Enqueue);

    app.Use(async (context, next) =>
    {
      try
      {
        await innerMiddleware(context, next);
      }
      finally
      {
        if (context.Request.Path == "/test/look")
        {
          lookExited.TrySetResult();
        }
        else if (context.Request.Path == "/test/cut-body-rst")
        {
          cutBodyExited.TrySetResult();
        }
        else if (context.Request.Path == "/test/cut-body-fin")
        {
          cutBodyFinExited.TrySetResult();
        }
      }
    });

    app.MapPost("/test/look", async (HttpContext context) =>
    {
      lookEntered.TrySetResult();
      await Task.Delay(Timeout.Infinite, context.RequestAborted);
      return Results.Ok();
    });

    app.MapPost("/test/cut-body-rst", async (HttpContext context) =>
    {
      using var _ = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
      return Results.Ok();
    });

    app.MapPost("/test/cut-body-fin", async (HttpContext context) =>
    {
      using var _ = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
      return Results.Ok();
    });

    app.MapGet("/test/fault", () =>
    {
      throw new InvalidOperationException("simulated engine fault");
#pragma warning disable CS0162
      return Results.Ok();
#pragma warning restore CS0162
    });

    app.MapGet("/test/internal-cancel", () =>
    {
      throw new OperationCanceledException("simulated internal timeout");
#pragma warning disable CS0162
      return Results.Ok();
#pragma warning restore CS0162
    });

    app.MapGet("/test/shutdown-cancel", () =>
    {
      stoppingSource.Cancel();
      throw new OperationCanceledException("engine stopping");
#pragma warning disable CS0162
      return Results.Ok();
#pragma warning restore CS0162
    });

    await app.StartAsync();
    try
    {
      var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
      var uri = new Uri(address);
      using var http = new HttpClient { BaseAddress = uri, Timeout = TestWait.Limit };

      // Test 1: caller aborts while request work waits on RequestAborted -> no error line.
      using (var callerAbort = new CancellationTokenSource())
      {
        var pending = http.PostAsync("/test/look", new StringContent("{}", Encoding.UTF8, "application/json"), callerAbort.Token);
        await lookEntered.Task.WaitAsync(TestWait.Limit);
        callerAbort.Cancel();
        try
        {
          await pending;
        }
        catch (OperationCanceledException)
        {
          // Expected on caller cancel.
        }
      }

      await lookExited.Task.WaitAsync(TestWait.Limit);
      Require(errors.IsEmpty, $"Caller abort must write no error line; got: {string.Join(" | ", errors)}");

      // Test 2a: caller cuts request body short with socket reset (RST) -> no error line.
      await SendTruncatedBodyAsync(uri, "/test/cut-body-rst", resetSocket: true);
      await cutBodyExited.Task.WaitAsync(TestWait.Limit);
      Require(errors.IsEmpty, $"Cut request body (RST) must write no error line; got: {string.Join(" | ", errors)}");

      // Test 2b: caller cuts request body short with graceful close (FIN) -> no error line.
      await SendTruncatedBodyAsync(uri, "/test/cut-body-fin", resetSocket: false);
      await cutBodyFinExited.Task.WaitAsync(TestWait.Limit);
      Require(errors.IsEmpty, $"Cut request body (FIN) must write no error line; got: {string.Join(" | ", errors)}");

      // Test 3: real fault (InvalidOperationException) logs error line and returns 500 JSON error.
      using (var faultResponse = await http.GetAsync("/test/fault"))
      {
        var faultBody = await faultResponse.Content.ReadAsStringAsync();
        Require(faultResponse.StatusCode == HttpStatusCode.InternalServerError, $"Fault must return 500; got {(int)faultResponse.StatusCode} {faultBody}.");
        Require(faultBody.Contains("simulated engine fault", StringComparison.Ordinal), $"Fault response must include error message; got {faultBody}.");
      }

      Require(errors.TryDequeue(out var faultLog) && faultLog.Contains("Unhandled sidecar runtime error:", StringComparison.Ordinal) && faultLog.Contains("InvalidOperationException", StringComparison.Ordinal),
          $"Fault must log unhandled error with InvalidOperationException; got: {faultLog}");
      Require(errors.IsEmpty, $"Expected exactly one error line for fault; extra: {string.Join(" | ", errors)}");

      // Test 4: internal OperationCanceledException while request is not aborted and engine is not stopping logs error line and returns 500.
      using (var cancelResponse = await http.GetAsync("/test/internal-cancel"))
      {
        var cancelBody = await cancelResponse.Content.ReadAsStringAsync();
        Require(cancelResponse.StatusCode == HttpStatusCode.InternalServerError, $"Non-aborted OperationCanceledException must return 500; got {(int)cancelResponse.StatusCode} {cancelBody}.");
      }

      Require(errors.TryDequeue(out var cancelLog) && cancelLog.Contains("Unhandled sidecar runtime error:", StringComparison.Ordinal) && cancelLog.Contains("OperationCanceledException", StringComparison.Ordinal),
          $"Non-aborted OperationCanceledException must log unhandled error; got: {cancelLog}");
      Require(errors.IsEmpty, $"Expected exactly one error line for internal cancel; extra: {string.Join(" | ", errors)}");

      // Bonus: engine shutdown cancellation writes no error line.
      using (var shutdownResponse = await http.GetAsync("/test/shutdown-cancel"))
      {
        Require(shutdownResponse.StatusCode == HttpStatusCode.OK && (await shutdownResponse.Content.ReadAsStringAsync()).Length == 0,
            $"Shutdown-cancelled request must write no error response; got {(int)shutdownResponse.StatusCode}.");
      }

      Require(errors.IsEmpty, $"Engine shutdown cancellation must write no error line; got: {string.Join(" | ", errors)}");

      // Direct unit checks of SidecarRequestErrors.IsCallerEnded negative cases:
      // 1) A real domain fault (InvalidOperationException) is still logged even if RequestAborted is set.
      using var aborted = new CancellationTokenSource();
      aborted.Cancel();
      Require(!SidecarRequestErrors.IsCallerEnded(new InvalidOperationException("real fault"), aborted.Token, CancellationToken.None),
          "InvalidOperationException must not be suppressed even when RequestAborted is cancelled.");
      // 2) BadHttpRequestException / IOException / OperationCanceledException when neither caller nor engine cancelled is still logged.
      Require(!SidecarRequestErrors.IsCallerEnded(new BadHttpRequestException("bad request"), CancellationToken.None, CancellationToken.None),
          "Non-aborted BadHttpRequestException must not be suppressed.");
      Require(!SidecarRequestErrors.IsCallerEnded(new IOException("disk error"), CancellationToken.None, CancellationToken.None),
          "Non-aborted IOException must not be suppressed.");
      Require(!SidecarRequestErrors.IsCallerEnded(new OperationCanceledException("timeout"), CancellationToken.None, CancellationToken.None),
          "Non-aborted OperationCanceledException must not be suppressed.");
    }
    finally
    {
      await app.StopAsync();
    }
  }

  /// <summary>
  /// Production-path test: starts the real sidecar process, sends a folder look over the real
  /// /api/app/folders/look endpoint, aborts it mid-flight, also sends a truncated POST body to
  /// /api/app/query, and verifies stderr has zero "Unhandled sidecar runtime error" lines.
  /// </summary>
  private static async Task LiveSidecarAddPhotosLookAbortWritesNoUnhandledErrorAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "retrieval");
    var retrievalRoot = Path.Combine(repoRoot, "testdata", "corpora", "retrieval");
    await GoalFolder.UseAsync("request-cancel-live", async root =>
    {
      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      var uri = engine.Http.BaseAddress!;

      // Abort a real Add Photos look request mid-flight against the 4,703-file Retrieval tree.
      for (var attempt = 0; attempt < 3; attempt++)
      {
        using var abort = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
        try
        {
          var payload = JsonSerializer.Serialize(new { path = retrievalRoot });
          using var _ = await engine.Http.PostAsync("/api/app/folders/look", new StringContent(payload, Encoding.UTF8, "application/json"), abort.Token);
        }
        catch (OperationCanceledException)
        {
          // Expected client abort.
        }
      }

      // Cut a POST body short on a real sidecar JSON route.
      await SendTruncatedBodyAsync(uri, "/api/app/query", resetSocket: true);
      await SendTruncatedBodyAsync(uri, "/api/app/query", resetSocket: false);

      // Confirm the engine stays healthy and responsive after the aborts.
      using var health = await engine.Http.GetAsync("/api/app/health");
      Require(health.IsSuccessStatusCode, $"Sidecar must remain healthy after client aborts; got {(int)health.StatusCode}.");
      Require(!engine.Output.Contains("Unhandled sidecar runtime error", StringComparison.Ordinal),
          $"Real sidecar must not log 'Unhandled sidecar runtime error' for aborted look or cut request body. Output:\n{engine.Output}");
      return true;
    });
  }

  private static async Task SendTruncatedBodyAsync(Uri baseUri, string path, bool resetSocket)
  {
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(baseUri.Host, baseUri.Port);
    var raw = $"POST {path} HTTP/1.1\r\nHost: {baseUri.Host}:{baseUri.Port}\r\nContent-Type: application/json\r\nContent-Length: 4096\r\nConnection: close\r\n\r\n{{\"partial\":";
    var bytes = Encoding.ASCII.GetBytes(raw);
    var stream = tcp.GetStream();
    await stream.WriteAsync(bytes);
    await stream.FlushAsync();
    if (resetSocket)
    {
      tcp.Client.LingerState = new LingerOption(true, 0);
    }

    tcp.Close();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
