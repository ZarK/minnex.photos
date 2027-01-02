using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// REST and mobile HTTPS bootstrap endpoints for Settings -&gt; Network &amp; devices, Connect to another computer,
/// QR pairing, per-device revocation, and the embedded multi-Node compute monitor.
/// </summary>
public static class NetworkDevicesEndpoints
{
  private sealed record RenameBody(string? Name);

  private sealed record AccessBody(bool Enabled, int? Port = null, string? BindAddress = null, bool? RequireHttps = null, bool? AllowEdits = null);

  private sealed record PairBody(string? UsageMode = null, bool? AllowEdits = null);

  private sealed record RedeemBody(string? Code, string? DeviceName = null, string? DeviceKind = null);

  private sealed record ToggleNodeBody(bool Enabled);

  private sealed record PairNodeBody(
      string? ComputerName,
      string? IpAddress,
      string? Code,
      string? HardwareModel = null,
      string? HardwareCapacity = null);

  private sealed record PauseBody(string? Mode);

  private sealed record BoolToggleBody(bool Enabled);

  internal static WebApplication MapNetworkDevicesEndpoints(this WebApplication app, NetworkDevicesService service)
  {
    app.MapMethods("/api/app/network/status", new[] { HttpMethods.Get, HttpMethods.Head }, async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      if (context.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem))
      {
        return Results.Json(new
        {
          error = new { code = "device_scope_forbidden", message = "Host management actions must be performed on the host computer." },
        }, statusCode: StatusCodes.Status403Forbidden);
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/network/computer-name", async (HttpContext context) =>
    {
      var body = await ReadJsonBodyAsync<RenameBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with a computer name.");
      }

      var (ok, error, name) = service.RenameComputer(body.Name);
      if (!ok)
      {
        return BadRequest("invalid_computer_name", error ?? "Invalid computer name.");
      }

      return Results.Json(new
      {
        computerName = name,
        status = await service.GetStatusAsync(context.RequestAborted),
      });
    });

    app.MapPost("/api/app/network/access", async (HttpContext context) =>
    {
      var body = await ReadJsonBodyAsync<AccessBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with enabled.");
      }

      if (body.RequireHttps == false)
      {
        return Results.Json(new
        {
          error = new { code = "https_required", message = "Authenticated HTTPS is mandatory for library sharing." },
        }, statusCode: StatusCodes.Status400BadRequest);
      }

      var (ok, error) = await service.SetNetworkAccessAsync(body.Enabled, body.Port, body.BindAddress, body.RequireHttps, body.AllowEdits, context.RequestAborted);
      if (!ok)
      {
        var isNodeUnavailable = IsNodeUnavailableMessage(error);
        return Results.Json(new
        {
          error = new
          {
            code = isNodeUnavailable ? "node_unavailable" : "invalid_network_access",
            message = error ?? "Network access could not be updated.",
          },
        }, statusCode: isNodeUnavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest);
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/network/pair", async (HttpContext context) =>
    {
      PairBody? body = null;
      if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
      {
        body = await ReadJsonBodyAsync<PairBody>(context);
        if (body is null)
        {
          return BadRequest("invalid_json", "Send a valid JSON body.");
        }
      }

      var (ok, error, session) = await service.CreateViewerPairingSessionAsync(body?.UsageMode, body?.AllowEdits, context.RequestAborted);
      if (!ok || session is null)
      {
        var isNodeUnavailable = IsNodeUnavailableMessage(error);
        return Results.Json(new
        {
          error = new
          {
            code = isNodeUnavailable ? "node_unavailable" : "pairing_unavailable",
            message = error ?? "Minnex Node is not running. Start Minnex Node to pair a device.",
          },
        }, statusCode: isNodeUnavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest);
      }

      return Results.Json(new
      {
        pairing = new
        {
          id = session.Id,
          code = session.Code,
          formattedCode = session.FormattedCode,
          pairingUrl = session.PairingUrl,
          gatewayUrl = session.GatewayUrl,
          usageMode = session.UsageMode,
          createdAt = session.CreatedAt,
          expiresAt = session.ExpiresAt,
          remainingSeconds = session.RemainingSeconds,
          qrSvg = session.QrSvg,
          addresses = session.Addresses?.Select(a => new
          {
            address = a.Address,
            kind = a.Kind,
            label = a.Label,
            isTailscale = a.IsTailscale,
            gatewayUrl = a.GatewayUrl,
            pairUrl = a.PairUrl,
            qrSvg = a.QrSvg,
          }),
        },
        status = await service.GetStatusAsync(context.RequestAborted),
      });
    });

    app.MapPost("/api/app/network/pair/{inviteId}/close", async (string inviteId, HttpContext context) =>
    {
      var (ok, error) = await service.ClosePairingInviteAsync(inviteId, context.RequestAborted);
      if (!ok)
      {
        var isNodeUnavailable = IsNodeUnavailableMessage(error);
        return Results.Json(new
        {
          error = new
          {
            code = isNodeUnavailable ? "node_unavailable" : "invite_close_failed",
            message = error ?? "Could not close pairing invite.",
          },
        }, statusCode: isNodeUnavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound);
      }

      return Results.Json(new
      {
        closed = true,
        inviteId,
        status = await service.GetStatusAsync(context.RequestAborted),
      });
    });

    app.MapPost("/api/app/network/pair/redeem", () =>
        Results.Json(new
        {
          error = new
          {
            code = "pairing_authority_retired",
            message = "Device pairing is managed exclusively by Minnex Node (/pair/redeem).",
          },
        }, statusCode: StatusCodes.Status410Gone));

    app.MapPatch("/api/app/network/devices/{deviceId}", async (string deviceId, HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var body = await ReadJsonBodyAsync<RenameBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with a device name.");
      }

      var outcome = await service.RenameDeviceAsync(deviceId, body.Name, context.RequestAborted);
      if (!outcome.Ok)
      {
        return Results.Json(new
        {
          error = new
          {
            code = outcome.ErrorCode ?? "device_rename_failed",
            message = outcome.ErrorMessage ?? "Paired device could not be renamed.",
          },
        }, statusCode: outcome.StatusCode);
      }

      return Results.Json(new
      {
        device = new
        {
          id = deviceId,
          name = outcome.Name,
        },
        status = await service.GetStatusAsync(context.RequestAborted),
      });
    });

    app.MapDelete("/api/app/network/devices/{deviceId}", async (string deviceId, HttpContext context) =>
    {
      if (!await service.RevokeDeviceAsync(deviceId, context.RequestAborted))
      {
        return Results.Json(new
        {
          error = new { code = "device_not_found", message = "Paired device not found." },
        }, statusCode: StatusCodes.Status404NotFound);
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapMethods("/api/app/network/discover", new[] { HttpMethods.Get, HttpMethods.Head }, async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      if (context.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem))
      {
        return Results.Json(new
        {
          error = new { code = "device_scope_forbidden", message = "Host management actions must be performed on the host computer." },
        }, statusCode: StatusCodes.Status403Forbidden);
      }

      var computers = await service.DiscoverComputersAsync(context.RequestAborted);
      return Results.Json(new
      {
        computers = computers.Select(c => new
        {
          id = c.Id,
          computerName = c.ComputerName,
          ipAddress = c.IpAddress,
          osName = c.OsName,
          hardwareSummary = c.HardwareSummary,
          photoCount = c.PhotoCount,
          gatewayUrl = c.GatewayUrl,
          isTailscale = c.IsTailscale,
        }),
      });
    });

    app.MapPost("/api/app/network/nodes/{nodeId}/toggle", async (string nodeId, HttpContext context) =>
    {
      var body = await ReadJsonBodyAsync<ToggleNodeBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with enabled.");
      }

      var (ok, error) = await service.ToggleComputeNodeAsync(nodeId, body.Enabled, context.RequestAborted);
      if (!ok)
      {
        var isNodeUnavailable = IsNodeUnavailableMessage(error);
        return Results.Json(
            new { error = new { code = isNodeUnavailable ? "node_unavailable" : "node_not_found", message = error } },
            statusCode: isNodeUnavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound);
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/network/nodes/pair-code", async (HttpContext context) =>
    {
      PairBody? body = null;
      if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
      {
        body = await ReadJsonBodyAsync<PairBody>(context);
        if (body is null)
        {
          return BadRequest("invalid_json", "Send a valid JSON body.");
        }
      }

      var (ok, error, session) = await service.OpenLocalNodePairingWindowAsync(body?.UsageMode, context.RequestAborted);
      if (!ok || session is null)
      {
        var isNodeUnavailable = IsNodeUnavailableMessage(error);
        return Results.Json(new
        {
          error = new
          {
            code = isNodeUnavailable ? "node_unavailable" : "node_pairing_unavailable",
            message = error ?? "Minnex Node could not open a pairing window.",
          },
        }, statusCode: isNodeUnavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest);
      }

      return Results.Json(new
      {
        pairing = new
        {
          id = session.Id,
          code = session.Code,
          formattedCode = session.FormattedCode,
          pairingUrl = session.PairingUrl,
          gatewayUrl = session.GatewayUrl,
          usageMode = session.UsageMode,
          createdAt = session.CreatedAt,
          expiresAt = session.ExpiresAt,
          remainingSeconds = session.RemainingSeconds,
          qrSvg = session.QrSvg,
          addresses = session.Addresses?.Select(a => new
          {
            address = a.Address,
            kind = a.Kind,
            label = a.Label,
            isTailscale = a.IsTailscale,
            gatewayUrl = a.GatewayUrl,
            pairUrl = a.PairUrl,
            qrSvg = a.QrSvg,
          }),
        },
        status = await service.GetStatusAsync(context.RequestAborted),
      });
    });

    app.MapPost("/api/app/network/nodes/pair", async (HttpContext context) =>
    {
      var body = await ReadJsonBodyAsync<PairNodeBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with computerName, ipAddress, and code.");
      }

      var (ok, error, node) = await service.PairRemoteNodeAsync(
          body.ComputerName,
          body.IpAddress,
          body.Code,
          body.HardwareModel,
          body.HardwareCapacity,
          context.RequestAborted);
      if (!ok || node is null)
      {
        return BadRequest("invalid_node_pair", error ?? "Could not pair compute Node.");
      }

      return Results.Json(new
      {
        node = new
        {
          id = node.Id,
          computerName = node.ComputerName,
          ipAddress = node.IpAddress,
          hardwareModel = node.HardwareModel,
          hardwareCapacity = node.HardwareCapacity,
          enabled = node.Enabled,
        },
        status = await service.GetStatusAsync(context.RequestAborted),
      });
    });

    app.MapDelete("/api/app/network/nodes/{nodeId}", async (string nodeId, HttpContext context) =>
    {
      var (ok, error) = await service.RemoveComputeNodeAsync(nodeId, context.RequestAborted);
      if (!ok)
      {
        var statusCode = string.Equals(nodeId, NetworkDevicesService.ThisComputerNodeId, StringComparison.Ordinal)
            ? StatusCodes.Status400BadRequest
            : StatusCodes.Status404NotFound;
        return Results.Json(new { error = new { code = "node_remove_failed", message = error } }, statusCode: statusCode);
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/network/compute/pause", async (HttpContext context) =>
    {
      var body = await ReadJsonBodyAsync<PauseBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with mode.");
      }

      var (ok, error) = service.SetComputePause(body.Mode);
      if (!ok)
      {
        return BadRequest("invalid_pause_mode", error ?? "Unsupported pause mode.");
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/network/compute/remote-jobs", async (HttpContext context) =>
    {
      var body = await ReadJsonBodyAsync<BoolToggleBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with enabled.");
      }

      var (ok, error, _) = await service.SetAllowRemoteComputeAsync(body.Enabled, context.RequestAborted);
      if (!ok)
      {
        return Results.Json(new
        {
          error = new
          {
            code = "remote_compute_unavailable",
            message = error ?? "Minnex Node could not update AI compute sharing.",
          },
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/network/compute/autostart", async (HttpContext context) =>
    {
      var body = await ReadJsonBodyAsync<BoolToggleBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with enabled.");
      }

      var (ok, error) = await service.SetStartNodeOnSignInAsync(body.Enabled, context.RequestAborted);
      if (!ok)
      {
        return Results.Json(new { error = new { code = "autostart_failed", message = error } }, statusCode: StatusCodes.Status503ServiceUnavailable);
      }

      return Results.Json(await service.GetStatusAsync(context.RequestAborted));
    });

    app.MapPost("/api/app/network/nodes/{nodeId}/sync-packs", async (string nodeId, HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var outcome = await service.SyncRemoteNodePacksAsync(nodeId, context.RequestAborted);
      if (!outcome.Ok)
      {
        return Results.Json(new
        {
          error = new
          {
            code = outcome.ReasonCode,
            message = outcome.Message,
            hint = outcome.Hint,
          },
          supported = outcome.Supported,
          syncState = outcome.SyncState,
          requestedPacks = outcome.RequestedPacks,
          installedPacks = outcome.InstalledPacks,
          startedPacks = outcome.StartedPacks,
        }, statusCode: outcome.StatusCode);
      }

      return Results.Json(new
      {
        ok = true,
        supported = outcome.Supported,
        syncState = outcome.SyncState,
        reasonCode = outcome.ReasonCode,
        requestedPacks = outcome.RequestedPacks,
        installedPacks = outcome.InstalledPacks,
        startedPacks = outcome.StartedPacks,
        message = outcome.Message,
        status = await service.GetStatusAsync(context.RequestAborted),
      }, statusCode: outcome.StatusCode);
    });

    app.MapPost("/api/app/network/compute/tray", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var body = await ReadJsonBodyAsync<BoolToggleBody>(context);
      if (body is null)
      {
        return BadRequest("invalid_json", "Send a JSON body with enabled.");
      }

      var outcome = await service.SetNodeTrayAsync(body.Enabled, context.RequestAborted);
      if (!outcome.Ok)
      {
        return Results.Json(new
        {
          error = new
          {
            code = outcome.ReasonCode,
            message = outcome.Message,
            hint = outcome.Hint,
          },
          supported = outcome.Supported,
        }, statusCode: outcome.StatusCode);
      }

      return Results.Json(new
      {
        ok = true,
        supported = outcome.Supported,
        enabled = body.Enabled,
        message = outcome.Message,
        status = await service.GetStatusAsync(context.RequestAborted),
      });
    });

    app.MapPost("/api/app/network/compute/dashboard", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      if (!AppHosting.IsLoopback(context))
      {
        return Results.Json(new
        {
          error = new
          {
            code = "local_only",
            message = "Opening the Minnex Node dashboard is available only on the host computer.",
          },
        }, statusCode: StatusCodes.Status403Forbidden);
      }

      var outcome = await service.OpenNodeDashboardAsync(context.RequestAborted);
      if (!outcome.Ok)
      {
        return Results.Json(new
        {
          error = new
          {
            code = outcome.ReasonCode,
            message = outcome.Message,
            hint = outcome.Hint,
          },
          supported = outcome.Supported,
        }, statusCode: outcome.StatusCode);
      }

      return Results.Json(new
      {
        ok = true,
        supported = outcome.Supported,
        message = outcome.Message,
        dashboardUrl = outcome.DashboardUrl,
      });
    });

    app.MapMethods("/api/app/network/local-ca.mobileconfig", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      var plist = service.BuildMobileConfigPlist();
      context.Response.Headers.CacheControl = "no-store";
      context.Response.Headers["Content-Disposition"] = "attachment; filename=\"minnex-photos-ca.mobileconfig\"";
      return Results.Content(plist, "application/x-apple-aspen-config; charset=utf-8");
    });

    app.MapMethods("/pair", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      var host = context.Request.Host.Value ?? string.Empty;
      var isTailscale = host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
          || context.Request.Query["tailscale"].ToString() == "1";
      var html = service.BuildMobileBootstrapHtml(prefilledCode: null, host, isTailscale, context.Request.PathBase.Value ?? string.Empty);
      context.Response.Headers.CacheControl = "no-store";
      return Results.Content(html, "text/html; charset=utf-8");
    });

    return app;
  }

  private static bool IsNodeUnavailableMessage(string? message) =>
      string.IsNullOrWhiteSpace(message)
      || message.Contains("not running", StringComparison.OrdinalIgnoreCase)
      || message.Contains("not available", StringComparison.OrdinalIgnoreCase)
      || message.Contains("not reachable", StringComparison.OrdinalIgnoreCase)
      || message.Contains("Could not reach", StringComparison.OrdinalIgnoreCase);

  private static IResult BadRequest(string code, string message) =>
      Results.Json(new { error = new { code, message } }, statusCode: StatusCodes.Status400BadRequest);

  private static async Task<T?> ReadJsonBodyAsync<T>(HttpContext context) where T : class
  {
    try
    {
      return await JsonSerializer.DeserializeAsync<T>(
          context.Request.Body,
          new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
          context.RequestAborted).ConfigureAwait(false);
    }
    catch (JsonException)
    {
      return null;
    }
  }
}
