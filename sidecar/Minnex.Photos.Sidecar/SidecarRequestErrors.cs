namespace Minnex.Photos.Sidecar;

/// <summary>
/// Outermost HTTP error handling for the sidecar: expected caller aborts and engine shutdown
/// cancellations stop quietly without logging unhandled runtime errors (NFR-43), while internal
/// faults and timeouts are logged and answered as before.
/// </summary>
internal static class SidecarRequestErrors
{
  public static Func<HttpContext, RequestDelegate, Task> Middleware(
      CancellationToken applicationStopping,
      Func<HttpContext, Exception, Task> writeException,
      Action<string> writeErrorLine) =>
      async (context, next) =>
      {
        try
        {
          await next(context).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallerEnded(ex, context.RequestAborted, applicationStopping))
        {
          // The caller ended the request or the engine is stopping: write no error and no response.
        }
        catch (Exception ex)
        {
          writeErrorLine($"Unhandled sidecar runtime error: {ex}");
          if (context.Response.HasStarted)
          {
            context.Abort();
            return;
          }

          await writeException(context, ex).ConfigureAwait(false);
        }
      };

  internal static bool IsCallerEnded(
      Exception exception,
      CancellationToken requestAborted,
      CancellationToken applicationStopping)
  {
    if (!requestAborted.IsCancellationRequested && !applicationStopping.IsCancellationRequested)
    {
      return false;
    }

    return exception is OperationCanceledException or BadHttpRequestException or IOException;
  }
}
