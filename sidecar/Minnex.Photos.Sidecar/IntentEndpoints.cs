using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The REST routes of user intent: <c>POST /api/app/intent/&lt;command&gt;</c> (JSON-RPC
/// <c>intent.&lt;command&gt;</c>), the histories, the settings and the change feed that
/// <c>intent.applied</c> is read from.
/// </summary>
internal static class IntentEndpoints
{
  private const int DefaultHistoryLimit = 8;
  private const int MaxHistoryLimit = 500;
  private const int DefaultFeedLimit = 100;
  private const int MaxFeedLimit = 1_000;

  /// <summary>The most photo ids a feed lists for one change set unless asked for more.</summary>
  private const int DefaultIdsCap = 400;

  /// <summary>
  /// Maps the routes to the intent service registered in the application, so that the identity
  /// service carries intent through the same one. Without a registered service it builds one
  /// from the registered parts (the library identity service's targets, identity operations and
  /// events, and the evidence of the stages); without registered targets it reads the library
  /// identity tables.
  /// </summary>
  public static void Map(WebApplication app, string databasePath)
  {
    var intent = app.Services.GetService<IntentService>() ?? new IntentService(databasePath, new IntentServices(
        app.Services.GetService<IIntentTargets>() ?? new LibraryIdentityIntentTargets(),
        app.Services.GetService<IIntentIdentityOperations>(),
        app.Services.GetService<IMinnexItemEvents>(),
        app.Services.GetService<IIntentEvidence>(),
        app.Services.GetService<IIntentDerivationPlan>(),
        LibraryHost.Id));

    app.MapPost("/api/app/intent/{command}", async (HttpContext context, string command) =>
    {
      // A command is JSON from the engine's own pages or from a program without a page. A form or a page of another
      // site cannot send one: it cannot send JSON to another origin without asking first, and its origin is not ours.
      if (!context.Request.HasJsonContentType())
      {
        return ErrorResult(context, StatusCodes.Status415UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE", "A command is sent as application/json.", null);
      }

      if (IsForeignOrigin(context.Request))
      {
        return ErrorResult(context, StatusCodes.Status403Forbidden, "FOREIGN_ORIGIN", "A command is sent from the engine's own pages.", null);
      }

      IntentCommandRequest request;
      try
      {
        request = await ReadRequestAsync(context, command);
      }
      catch (IntentValidationException ex)
      {
        return ValidationError(context, ex);
      }

      if (context.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem)
          && string.Equals(command, "settings.set", StringComparison.Ordinal)
          && request.Payload.ValueKind == JsonValueKind.Object
          && request.Payload.TryGetProperty("key", out var keyProp)
          && keyProp.ValueKind == JsonValueKind.String
          && keyProp.GetString()?.Trim().StartsWith("surfaces.", StringComparison.Ordinal) == true)
      {
        return ErrorResult(context, StatusCodes.Status403Forbidden, "device_scope_forbidden", "Host management actions must be performed on the host computer.", null);
      }

      try
      {
        return Results.Json(ToJson(intent.Execute(request)));
      }
      catch (IntentValidationException ex)
      {
        return ValidationError(context, ex);
      }
    });

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/history", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string minnexItemId) =>
        Page(context, (offset, limit) => intent.MinnexItemHistory(minnexItemId, offset, limit)));
    app.MapMethods("/api/app/minnex-items/{minnexItemId}/intent", new[] { HttpMethods.Get, HttpMethods.Head }, (string minnexItemId) =>
        Results.Json(intent.MinnexItemIntent(minnexItemId)));
    app.MapMethods("/api/app/people/{personId}/history", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string personId) =>
        Page(context, (offset, limit) => intent.PersonHistory(personId, offset, limit)));
    app.MapMethods("/api/app/settings/history", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
        Page(context, intent.SettingsHistory));
    app.MapMethods("/api/app/settings", new[] { HttpMethods.Get, HttpMethods.Head }, () => Results.Json(intent.Settings()));
    app.MapMethods("/api/app/intent/changes", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      var after = ReadLong(context, "after", 0, long.MaxValue, 0);
      var before = ReadLong(context, "before", 0, long.MaxValue, -1);
      var limit = ReadLong(context, "limit", 1, MaxFeedLimit, DefaultFeedLimit);
      var idsCap = ReadLong(context, "idsCap", 0, int.MaxValue, DefaultIdsCap);
      if (after is null || before is null || limit is null || idsCap is null)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "after, before, limit and idsCap must be whole numbers in range.", new { field = after is null ? "after" : before is null ? "before" : limit is null ? "limit" : "idsCap" });
      }

      // ?ids=a,b reads those change sets, in feed order: the changes a background work follows.
      if (context.Request.Query["ids"].ToString() is { Length: > 0 } listed)
      {
        var ids = listed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        return ids.Length > MaxFeedLimit
            ? ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", $"ids names at most {MaxFeedLimit} change sets.", new { field = "ids" })
            : Results.Json(intent.ChangesById(ids, (int)idsCap.Value));
      }

      // ?before= reads back from a cursor, newest first (0 is the newest); without it the feed reads forward.
      return Results.Json(before.Value >= 0 ? intent.ChangesBefore(before.Value, (int)limit.Value, (int)idsCap.Value) : intent.ChangesAfter(after.Value, (int)limit.Value, (int)idsCap.Value));
    });
  }

  /// <summary>Reads the command envelope: { command?, targets, payload, group, session, surface, label, traceId, spanId }.</summary>
  private static async Task<IntentCommandRequest> ReadRequestAsync(HttpContext context, string command)
  {
    JsonDocument document;
    try
    {
      document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
    }
    catch (JsonException)
    {
      throw new IntentValidationException("body", "The body must be a JSON object.");
    }

    using (document)
    {
      var root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object)
      {
        throw new IntentValidationException("body", "The body must be a JSON object.");
      }

      if (Text(root, "command") is { } named && named != command)
      {
        throw new IntentValidationException("command", $"The body names '{named}' but the route names '{command}'.");
      }

      var targets = new List<string>();
      if (root.TryGetProperty("targets", out var targetsElement) && targetsElement.ValueKind != JsonValueKind.Null)
      {
        if (targetsElement.ValueKind != JsonValueKind.Array)
        {
          throw new IntentValidationException("targets", "targets must be an array of ids.");
        }

        var index = 0;
        foreach (var target in targetsElement.EnumerateArray())
        {
          targets.Add(target.ValueKind == JsonValueKind.String
              ? target.GetString()!
              : throw new IntentValidationException(IntentCommandContext.TargetField(index), "A target is an id string."));
          index++;
        }
      }

      var payload = root.TryGetProperty("payload", out var payloadElement) ? payloadElement.Clone() : default;
      var dryRun = root.TryGetProperty("dryRun", out var dryRunElement) && dryRunElement.ValueKind != JsonValueKind.Null
          ? (dryRunElement.ValueKind is JsonValueKind.True or JsonValueKind.False
              ? dryRunElement.GetBoolean()
              : throw new IntentValidationException("dryRun", "dryRun must be a boolean."))
          : false;
      return new IntentCommandRequest(
          command,
          targets,
          payload,
          Text(root, "surface") ?? throw new IntentValidationException("surface", "surface is required: where the user made the decision."),
          Text(root, "group"),
          Text(root, "session"),
          Text(root, "label"),
          Text(root, "traceId") ?? context.Items["traceId"] as string,
          Text(root, "spanId") ?? context.Items["spanId"] as string,
          IntentActor.User,
          dryRun);
    }
  }

  private static string? Text(JsonElement root, string name) =>
      root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

  private static JsonObject ToJson(IntentCommandResult result)
  {
    var json = new JsonObject
    {
      ["command"] = result.Command,
      ["changeSetId"] = result.ChangeSetId,
      ["group"] = result.Group,
      ["logIds"] = Array(result.LogIds),
      ["affectedMinnexItemIds"] = Array(result.AffectedMinnexItemIds),
      ["affectedPersonIds"] = Array(result.AffectedPersonIds),
      ["derivations"] = Array(result.Derivations),
      ["created"] = new JsonObject(result.Created.Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone()))),
      ["label"] = result.Label,
      ["dryRun"] = result.DryRun,
    };
    if (result.Revert is { } revert)
    {
      json["revert"] = new JsonObject
      {
        ["revertedChangeSetIds"] = Array(revert.RevertedChangeSetIds),
        ["reverted"] = revert.Reverted,
        ["changedSince"] = revert.ChangedSince,
        ["changedSinceMinnexItems"] = revert.ChangedSinceMinnexItems,
        ["alreadyReverted"] = revert.AlreadyReverted,
      };
    }

    return json;
  }

  private static JsonArray Array(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)value).ToArray());

  private static IResult Page(HttpContext context, Func<int, int, IntentHistoryPage> read)
  {
    var offset = ReadLong(context, "offset", 0, int.MaxValue, 0);
    var limit = ReadLong(context, "limit", 1, MaxHistoryLimit, DefaultHistoryLimit);
    if (offset is null || limit is null)
    {
      return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "offset and limit must be whole numbers in range.", new { field = offset is null ? "offset" : "limit" });
    }

    var page = read((int)offset.Value, (int)limit.Value);
    return Results.Json(new JsonObject
    {
      ["total"] = page.Total,
      ["offset"] = offset.Value,
      ["entries"] = new JsonArray(page.Entries.Select(entry => (JsonNode?)new JsonObject
      {
        ["kind"] = entry.Kind,
        ["id"] = entry.Id,
        ["at"] = entry.At,
        ["text"] = entry.Text,
        ["action"] = entry.Action,
        ["command"] = entry.Command,
        ["surface"] = entry.Surface,
        ["actor"] = entry.Actor,
        ["changeSetId"] = entry.ChangeSetId,
        ["group"] = entry.Group,
        ["targetKind"] = entry.TargetKind,
        ["targetId"] = entry.TargetId,
        ["targetId2"] = entry.TargetId2,
        ["field"] = entry.Field,
        ["before"] = entry.Before?.DeepClone(),
        ["after"] = entry.After?.DeepClone(),
        ["canPutBack"] = entry.CanPutBack,
        ["reverted"] = entry.Reverted,
      }).ToArray()),
    });
  }

  private static long? ReadLong(HttpContext context, string name, long min, long max, long fallback)
  {
    var text = context.Request.Query[name].ToString();
    if (string.IsNullOrEmpty(text))
    {
      return fallback;
    }

    return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max ? value : null;
  }

  /// <summary>True when the request comes from a page of another origin than the engine's.</summary>
  internal static bool IsForeignOrigin(HttpRequest request)
  {
    if (request.Headers.Origin is not { Count: > 0 } origin)
    {
      return false;
    }

    if (request.HttpContext.Items.TryGetValue(RequestGuard.GatewayForwardedOriginItem, out var forwardedOriginObj)
        && forwardedOriginObj is string forwardedOrigin
        && forwardedOrigin.Length > 0)
    {
      return !string.Equals(origin.ToString(), forwardedOrigin, StringComparison.OrdinalIgnoreCase);
    }

    if (request.HttpContext.Items.TryGetValue(RequestGuard.GatewayForwardedHostItem, out var forwardedHostObj)
        && forwardedHostObj is string forwardedHost
        && forwardedHost.Length > 0)
    {
      return !string.Equals(origin.ToString(), $"https://{forwardedHost}", StringComparison.OrdinalIgnoreCase);
    }

    return !string.Equals(origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
  }

  private static IResult ValidationError(HttpContext context, IntentValidationException exception) =>
      ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", exception.Message, new { field = exception.Field });

  /// <summary>The engine's error body: { error: { code, message, details, traceId, spanId } }.</summary>
  private static IResult ErrorResult(HttpContext context, int statusCode, string code, string message, object? details) =>
      Results.Json(new
      {
        error = new
        {
          code,
          message,
          details,
          traceId = context.Items["traceId"] as string,
          spanId = context.Items["spanId"] as string,
        },
      }, statusCode: statusCode);
}
