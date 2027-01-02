// Settings, pipeline stages, compute/map packs, network pairing/nodes, and storage maintenance capabilities across `read` and `admin`.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal sealed partial class PhotoCapabilities
{
  private IEnumerable<PhotoCapability> AdminReads()
  {
    yield return Read(
        "photos.settings.get",
        "Get library and host settings",
        "Read all library settings and host viewer/surface preferences (with current values and whether each is at its default), plus optional About and software update status.",
        new JsonObject
        {
          ["key"] = String("Optional setting key filter (such as weather.enabled, ui.stackLevel, or surfaces.mcpPermissions)."),
          ["includeAbout"] = ScalarSchema("boolean", "Include application version, component notices, and update status."),
        },
        Array.Empty<string>(),
        SettingsGetAsync,
        AdminTag,
        ObjectSchema(new JsonObject
        {
          ["hostId"] = NullableString(),
          ["library"] = new JsonObject { ["type"] = "object" },
          ["viewer"] = new JsonObject { ["type"] = "object" },
          ["about"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }, "library", "viewer"));

    yield return Read(
        "photos.stages.list",
        "List pipeline stages, DAG, profiles, and hardware",
        "List every registered media processing pipeline stage with its availability, category, dependencies, execution profiles, and detected host hardware.",
        WithPagingFields(new JsonObject
        {
          ["includeDag"] = ScalarSchema("boolean", "Include resolved stage dependency DAG and tiers."),
          ["availableOnly"] = ScalarSchema("boolean", "Only list stages currently available on this computer."),
        }),
        Array.Empty<string>(),
        StagesListAsync,
        AdminTag,
        PagedSchema(GenericRecordSchema(), withTotal: true, extraProperties: new JsonObject
        {
          ["profiles"] = ArrayOf(GenericRecordSchema()),
          ["hardware"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["dag"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }));

    yield return Read(
        "photos.packs.list",
        "List AI model and offline map packs",
        "List first-run setup features, AI model packs, offline map regions, detailed map tile status, and Minnex Node readiness.",
        WithPagingFields(new JsonObject
        {
          ["featureId"] = String("Optional feature id filter."),
        }),
        Array.Empty<string>(),
        PacksListAsync,
        AdminTag,
        PagedSchema(GenericRecordSchema(), withTotal: true, extraProperties: new JsonObject
        {
          ["status"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["onboarding"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["detailedMaps"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }));

    yield return Read(
        "photos.networks.get",
        "Get network access, paired devices, and compute nodes",
        "Read LAN/Tailscale remote viewing status, paired viewer devices, connected multi-computer Minnex Node compute workers, and optionally discover nearby computers.",
        new JsonObject
        {
          ["discover"] = ScalarSchema("boolean", "Also probe LAN/Tailscale for nearby Minnex computers (default false)."),
        },
        Array.Empty<string>(),
        NetworksGetAsync,
        AdminTag,
        ObjectSchema(new JsonObject
        {
          ["computerName"] = ScalarSchema("string"),
          ["addresses"] = ArrayOf(GenericRecordSchema()),
          ["allowNetworkAccess"] = ScalarSchema("boolean"),
          ["gatewayUrl"] = NullableString(),
          ["gatewayPort"] = ScalarSchema("integer"),
          ["bindAddress"] = ScalarSchema("string"),
          ["hasCustomGateway"] = ScalarSchema("boolean"),
          ["activePairing"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["pairedDevices"] = ArrayOf(GenericRecordSchema()),
          ["computePool"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["discovered"] = new JsonObject { ["type"] = new JsonArray("array", "object", "null") },
        }));

    yield return Read(
        "photos.backends.list",
        "List external inference engines and model routes",
        "Read external OpenAI-compatible inference servers (Ollama, llama.cpp, LM Studio, vLLM), registered VLM functions, and active model routes on Minnex Node, optionally scanning local inference ports.",
        new JsonObject
        {
          ["discover"] = ScalarSchema("boolean", "Also probe local ports 11434, 1234, 8080, and 8000 for running OpenAI-compatible servers (default false)."),
        },
        Array.Empty<string>(),
        BackendsListAsync,
        AdminTag,
        ObjectSchema(new JsonObject
        {
          ["reachable"] = ScalarSchema("boolean"),
          ["nodeState"] = ScalarSchema("string"),
          ["problem"] = NullableString(),
          ["items"] = ArrayOf(GenericRecordSchema()),
          ["functions"] = ArrayOf(GenericRecordSchema()),
          ["routes"] = new JsonObject { ["type"] = "object" },
          ["discovered"] = new JsonObject { ["type"] = new JsonArray("array", "null") },
        }, "reachable", "nodeState", "items", "functions", "routes"));
  }

  private IEnumerable<PhotoCapability> AdminWrites()
  {
    yield return Write(
        "photos.settings.set",
        "Update library or host settings",
        "Update a library setting or host preference (including surface permission groups), import or set school calendar breaks, or configure automatic detailed map downloads and software updates.",
        new JsonObject
        {
          ["key"] = String("Setting key to update (such as weather.enabled, ui.stackLevel, surfaces.mcpPermissions, or surfaces.apiPermissions)."),
          ["value"] = AnyValueSchema("New setting value (boolean, string, number, array, object, or null)."),
          ["settings"] = new JsonObject { ["type"] = "array", ["items"] = GenericRecordSchema(), ["maxItems"] = 50, ["description"] = "Optional batch of { key, value } pairs to update in order." },
          ["schoolCalendarIcs"] = new JsonObject { ["type"] = "string", ["maxLength"] = 1_000_000, ["description"] = "Optional .ics iCalendar text to import into the user's school calendar." },
          ["schoolCalendarName"] = String("Optional calendar name when importing schoolCalendarIcs."),
          ["schoolYear"] = String("Optional school year (such as 2026-27) when setting schoolBreaks."),
          ["schoolBreaks"] = new JsonObject { ["type"] = "array", ["items"] = GenericRecordSchema(), ["description"] = "School break entries [{ kind, first, last, name? }] for schoolYear." },
          ["detailedMapsAutomatic"] = ScalarSchema("boolean", "Optional toggle for automatic street-level detailed map downloads."),
          ["updates"] = new JsonObject { ["type"] = "object", ["description"] = "Optional software update configuration { enabled?, channel?, checkNow? }." },
        },
        Array.Empty<string>(),
        SettingsSetAsync,
        PhotoPermissionGroup.Admin,
        AdminTag,
        idempotent: true);

    yield return Write(
        "photos.packs.install",
        "Install AI or offline map packs and manage setup locations",
        "Start installing a setup feature or regional map pack, re-check Minnex Node pack readiness, download offered detailed map areas, or update/complete first-run storage locations.",
        new JsonObject
        {
          ["featureId"] = String("Setup feature id to install (from photos.packs.list)."),
          ["regions"] = StringArraySchema("A map region code.", "Optional map region codes when installing regional map packs.", maxItems: 100),
          ["action"] = EnumSchema("Pack or setup action (default installFeature).", "installFeature", "checkNode", "downloadDetailedMaps", "setLocation", "completeOnboarding"),
          ["locationKey"] = EnumSchema("Storage location key when action is setLocation.", "data", "packs"),
          ["locationPath"] = String("Target folder path when action is setLocation."),
        },
        Array.Empty<string>(),
        PacksInstallAsync,
        PhotoPermissionGroup.Admin,
        AdminTag);

    yield return Write(
        "photos.packs.cancel",
        "Cancel an in-progress pack download or decline detailed maps",
        "Cancel an active AI model or regional map pack installation, or decline currently offered detailed map areas.",
        new JsonObject
        {
          ["featureId"] = String("Setup feature id whose active download should be cancelled."),
          ["regions"] = StringArraySchema("A map region code.", "Optional map region codes to cancel.", maxItems: 100),
          ["declineDetailedMaps"] = ScalarSchema("boolean", "When true, decline currently offered detailed map areas instead of cancelling a feature download."),
        },
        Array.Empty<string>(),
        PacksCancelAsync,
        PhotoPermissionGroup.Admin,
        AdminTag,
        idempotent: true);

    yield return Write(
        "photos.packs.remove",
        "Remove an installed AI or offline map pack",
        "Uninstall an AI model feature or regional map pack to reclaim disk space.",
        new JsonObject
        {
          ["featureId"] = String("Setup feature id to remove."),
          ["regions"] = StringArraySchema("A map region code.", "Optional map region codes to remove.", maxItems: 100),
        },
        new[] { "featureId" },
        PacksRemoveAsync,
        PhotoPermissionGroup.Admin,
        AdminTag,
        idempotent: true,
        destructive: true);

    yield return Write(
        "photos.networks.update",
        "Configure network access, paired viewer devices, and compute nodes",
        "Enable or disable LAN access, rename this computer, create or redeem device pairing codes, revoke a paired viewer device, pair/toggle/remove/sync a remote compute Node, toggle Minnex Node tray visibility, open the Minnex Node dashboard, or update remote compute pause and autostart settings.",
        new JsonObject
        {
          ["action"] = EnumSchema("Network or compute management action.", "access", "computerName", "createPairing", "closePairing", "redeemPairing", "revokeDevice", "pairNode", "toggleNode", "removeNode", "syncNodePacks", "computePause", "remoteJobs", "autostart", "tray", "openDashboard"),
          ["usageMode"] = EnumSchema("Invite usage mode when action is createPairing.", "single_use", "multi_device_window"),
          ["inviteId"] = String("Active invite identifier when action is closePairing."),
          ["allowEdits"] = ScalarSchema("boolean", "Whether paired viewers may make edits when action is access or createPairing."),
          ["enabled"] = ScalarSchema("boolean", "Boolean state for access, toggleNode, remoteJobs, autostart, or tray."),
          ["port"] = Integer("Optional HTTPS gateway port when action is access.", 1024, 65535),
          ["bindAddress"] = String("Optional bind address when action is access."),
          ["name"] = String("Computer display name for computerName or remote node computerName for pairNode."),
          ["code"] = String("8-character pairing code for redeemPairing or pairNode."),
          ["deviceName"] = String("Client device label when action is redeemPairing."),
          ["deviceKind"] = String("Client device kind when action is redeemPairing."),
          ["deviceId"] = String("Paired viewer device id when action is revokeDevice."),
          ["nodeId"] = String("Compute node id for toggleNode, removeNode, or syncNodePacks."),
          ["ipAddress"] = String("Remote compute node IP or hostname when action is pairNode."),
          ["hardwareModel"] = String("Optional hardware description when action is pairNode."),
          ["hardwareCapacity"] = String("Optional capacity tier when action is pairNode."),
          ["mode"] = EnumSchema("Compute pause mode when action is computePause.", "1h", "indefinite", "until-resumed", "resume", "none"),
        },
        new[] { "action" },
        NetworksUpdateAsync,
        PhotoPermissionGroup.Admin,
        AdminTag);

    yield return Write(
        "photos.backends.update",
        "Discover, add, remove, or route external inference engines",
        "Scan local OpenAI-compatible inference ports, register or remove an external inference server in Minnex Node (without echoing stored API keys), or route VLM tasks such as photos.food-reading.",
        new JsonObject
        {
          ["action"] = EnumSchema("External inference engine management action.", "discover", "add", "remove", "route"),
          ["url"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 512, ["description"] = "OpenAI-compatible server URL (http:// or https://) when action is add." },
          ["type"] = EnumSchema("Server API type when action is add (default openai).", "openai"),
          ["label"] = String("Optional display name when action is add."),
          ["apiKey"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 4096, ["description"] = "Optional API key when action is add. Forwarded to Minnex Node and never echoed back." },
          ["concurrency"] = Integer("Optional max concurrent requests (1 to 256) when action is add or route.", 1, 256),
          ["backendId"] = String("Configured backend identifier when action is remove, or target backend when action is route with routeKind 'url'."),
          ["functionId"] = String("Target function id when action is route (default photos.food-reading)."),
          ["routeKind"] = EnumSchema("Routing mode when action is route.", "auto", "url"),
          ["model"] = String("Model name on backendId when action is route and routeKind is 'url'."),
        },
        new[] { "action" },
        BackendsUpdateAsync,
        PhotoPermissionGroup.Admin,
        AdminTag);

    yield return Write(
        "photos.storages.maintain",
        "Delete cached thumbnails or reset the library database",
        "Delete cached thumbnails (triggering background regeneration) or reset the active library database and cache while leaving original photo files untouched. Non-dry-run calls require confirm: true.",
        new JsonObject
        {
          ["action"] = EnumSchema("Destructive maintenance action to perform.", "deleteThumbnails", "resetLibrary"),
          ["confirm"] = ScalarSchema("boolean", "Must be explicitly true to execute destructive maintenance when dryRun is not true."),
        },
        new[] { "action" },
        StoragesMaintainAsync,
        PhotoPermissionGroup.Admin,
        AdminTag,
        IntentWriteOutputSchema(new JsonObject
        {
          ["folders"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }),
        destructive: true);
  }

  private async Task<JsonObject> SettingsGetAsync(JsonObject arguments, CancellationToken token)
  {
    var settings = (JsonObject)(await GetAsync("/api/app/settings", token).ConfigureAwait(false)).DeepClone();
    if (Optional(arguments, "key") is { } key)
    {
      FilterSettingsObject(settings["library"] as JsonObject, key);
      FilterSettingsObject(settings["viewer"] as JsonObject, key);
    }

    if (OptionalBool(arguments, "includeAbout") == true)
    {
      settings["about"] = await GetAsync("/api/app/about", token).ConfigureAwait(false);
    }

    return Content(settings);
  }

  private static void FilterSettingsObject(JsonObject? dict, string key)
  {
    if (dict is null)
    {
      return;
    }

    foreach (var existing in dict.Select(p => p.Key).Where(k => !string.Equals(k, key, StringComparison.Ordinal)).ToList())
    {
      dict.Remove(existing);
    }
  }

  private async Task<JsonObject> StagesListAsync(JsonObject arguments, CancellationToken token)
  {
    var stagesResp = await GetAsync("/api/app/stages", token).ConfigureAwait(false);
    var profilesResp = await GetAsync("/api/app/config/profiles", token).ConfigureAwait(false);
    var hardwareResp = await GetAsync("/api/app/config/hardware", token).ConfigureAwait(false);
    var availableOnly = OptionalBool(arguments, "availableOnly") == true;
    var stages = (stagesResp["stages"] as JsonArray ?? new JsonArray())
        .OfType<JsonObject>()
        .Where(s => !availableOnly || s["availability"]?["available"]?.GetValueKind() == JsonValueKind.True)
        .ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var slice = stages.Skip(offset).Take(limit).Select(s => s.DeepClone()).ToArray();
    var result = new JsonObject
    {
      ["total"] = stages.Count,
      ["items"] = new JsonArray(slice),
      ["next"] = NextCursor(offset + slice.Length, stages.Count),
      ["profiles"] = (profilesResp["profiles"] as JsonArray ?? new JsonArray()).DeepClone(),
      ["hardware"] = hardwareResp.DeepClone(),
    };
    if (OptionalBool(arguments, "includeDag") == true)
    {
      result["dag"] = await GetAsync("/api/app/stages/dag", token).ConfigureAwait(false);
    }

    return Content(result);
  }

  private async Task<JsonObject> PacksListAsync(JsonObject arguments, CancellationToken token)
  {
    var onboarding = await GetAsync("/api/app/setup/onboarding", token).ConfigureAwait(false);
    var status = await GetAsync("/api/app/setup/status", token).ConfigureAwait(false);
    var detailedMaps = await GetAsync("/api/app/maps/detail", token).ConfigureAwait(false);
    var featureFilter = Optional(arguments, "featureId");
    var features = (onboarding["features"] as JsonArray ?? new JsonArray())
        .OfType<JsonObject>()
        .Where(f => featureFilter is null || string.Equals(f["id"]?.GetValue<string>(), featureFilter, StringComparison.Ordinal))
        .ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var slice = features.Skip(offset).Take(limit).Select(f => f.DeepClone()).ToArray();
    return Content(new JsonObject
    {
      ["total"] = features.Count,
      ["items"] = new JsonArray(slice),
      ["next"] = NextCursor(offset + slice.Length, features.Count),
      ["status"] = status.DeepClone(),
      ["onboarding"] = onboarding.DeepClone(),
      ["detailedMaps"] = detailedMaps.DeepClone(),
    });
  }

  private async Task<JsonObject> NetworksGetAsync(JsonObject arguments, CancellationToken token)
  {
    var status = (JsonObject)(await GetAsync("/api/app/network/status", token).ConfigureAwait(false)).DeepClone();
    if (OptionalBool(arguments, "discover") == true)
    {
      status["discovered"] = await GetAsync("/api/app/network/discover", token).ConfigureAwait(false);
    }

    return Content(status);
  }

  private async Task<JsonObject> BackendsListAsync(JsonObject arguments, CancellationToken token)
  {
    var snapshot = (JsonObject)(await GetAsync("/api/app/setup/backends", token).ConfigureAwait(false)).DeepClone();
    if (OptionalBool(arguments, "discover") == true && snapshot["reachable"]?.GetValueKind() == JsonValueKind.True)
    {
      var discovered = await PostAsync("/api/app/setup/backends/discover", new JsonObject(), token).ConfigureAwait(false);
      snapshot["discovered"] = discovered["items"]?.DeepClone() ?? new JsonArray();
    }

    return Content(snapshot);
  }

  private async Task<JsonObject> SettingsSetAsync(JsonObject arguments, CancellationToken token)
  {
    var hasKey = Optional(arguments, "key") is not null;
    var hasBatch = arguments["settings"] is not null;
    var hasIcs = Optional(arguments, "schoolCalendarIcs") is not null;
    var hasBreaks = arguments["schoolBreaks"] is not null;
    var hasMapsAuto = arguments["detailedMapsAutomatic"] is not null;
    var hasUpdates = arguments["updates"] is not null;
    var modeCount = (hasKey ? 1 : 0) + (hasBatch ? 1 : 0) + (hasIcs ? 1 : 0) + (hasBreaks ? 1 : 0) + (hasMapsAuto ? 1 : 0) + (hasUpdates ? 1 : 0);
    if (modeCount > 1)
    {
      throw new CapabilityProblem("Provide only one settings update mode per call (key/value, settings, schoolCalendarIcs, schoolBreaks, detailedMapsAutomatic, or updates).", field: "key");
    }

    if (Optional(arguments, "schoolCalendarIcs") is { } ics)
    {
      var payload = new JsonObject { ["ics"] = ics };
      if (Optional(arguments, "schoolCalendarName") is { } calName)
      {
        payload["name"] = calName;
      }

      return await IntentAsync("photos.settings.set", "schoolCalendar.import", Array.Empty<string>(), payload, arguments, token, surface: "settings", mapField: f => f == "ics" ? "schoolCalendarIcs" : f).ConfigureAwait(false);
    }

    if (arguments["schoolBreaks"] is JsonArray breaksArray)
    {
      var schoolYear = Optional(arguments, "schoolYear") ?? throw new CapabilityProblem("schoolYear is required when schoolBreaks is provided.", field: "schoolYear");
      return await IntentAsync(
          "photos.settings.set",
          "schoolCalendar.setBreaks",
          Array.Empty<string>(),
          new JsonObject { ["schoolYear"] = schoolYear, ["breaks"] = breaksArray.DeepClone() },
          arguments,
          token,
          surface: "settings",
          mapField: f => f == "breaks" ? "schoolBreaks" : f).ConfigureAwait(false);
    }

    if (OptionalBool(arguments, "detailedMapsAutomatic") is { } autoMaps)
    {
      return await RunIdempotentAsync("photos.settings.set", arguments, async ct =>
      {
        if (IsDryRun(arguments))
        {
          _ = await GetAsync("/api/app/maps/detail", ct).ConfigureAwait(false);
          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: automatic detailed map downloads would be turned {(autoMaps ? "on" : "off")}.",
            ["dryRun"] = true,
          };
        }

        await PostAsync("/api/app/maps/detail/automatic", new JsonObject { ["automatic"] = autoMaps }, ct).ConfigureAwait(false);
        return new JsonObject
        {
          ["changeId"] = $"maps_auto_{autoMaps}",
          ["summary"] = $"Automatic detailed map downloads turned {(autoMaps ? "on" : "off")}.",
          ["dryRun"] = false,
        };
      }, token).ConfigureAwait(false);
    }

    if (arguments["updates"] is JsonObject updatesObj)
    {
      ValidateUpdatesPayload(updatesObj);
      return await RunIdempotentAsync("photos.settings.set", arguments, async ct =>
      {
        if (IsDryRun(arguments))
        {
          var about = await GetAsync("/api/app/about", ct).ConfigureAwait(false);
          if (about["updateFeedEnabled"]?.GetValueKind() != JsonValueKind.True)
          {
            throw new CapabilityProblem("Automatic updates are disabled in Stage 0 evaluation builds.", "conflict", field: "updates");
          }

          if (updatesObj["checkNow"]?.GetValueKind() == JsonValueKind.True
              && about["updates"]?["enabled"]?.GetValueKind() != JsonValueKind.True)
          {
            throw new CapabilityProblem("Turn on automatic updates before checking for releases.", "conflict", field: "updates");
          }

          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = "Dry run: software update preferences validated.",
            ["dryRun"] = true,
          };
        }

        if (updatesObj["checkNow"]?.GetValueKind() == JsonValueKind.True)
        {
          var checkedNow = await PostAsync("/api/app/about/updates/check", new JsonObject(), ct).ConfigureAwait(false);
          return new JsonObject
          {
            ["changeId"] = "updates_check",
            ["summary"] = checkedNow["check"]?["message"]?.GetValue<string>() ?? checkedNow["message"]?.GetValue<string>() ?? "Checked for software updates.",
            ["dryRun"] = false,
          };
        }

        await PostAsync("/api/app/about/updates", (JsonObject)updatesObj.DeepClone(), ct).ConfigureAwait(false);
        return new JsonObject
        {
          ["changeId"] = "updates_prefs",
          ["summary"] = "Updated software update preferences.",
          ["dryRun"] = false,
        };
      }, token).ConfigureAwait(false);
    }

    if (arguments["settings"] is JsonArray batch)
    {
      if (batch.Count == 0 || batch.Count > 50)
      {
        throw new CapabilityProblem("settings array must contain 1 to 50 { key, value } entries.", field: "settings");
      }

      var pairs = new List<(string Key, JsonNode? Value)>(batch.Count);
      for (var i = 0; i < batch.Count; i++)
      {
        if (batch[i] is not JsonObject item || item["key"] is not JsonValue kVal || kVal.GetValueKind() != JsonValueKind.String || string.IsNullOrWhiteSpace(kVal.GetValue<string>()) || !item.ContainsKey("value"))
        {
          throw new CapabilityProblem($"settings[{i}] must be an object with non-empty 'key' and 'value'.", field: "settings");
        }

        pairs.Add((kVal.GetValue<string>().Trim(), item["value"]?.DeepClone()));
      }

      // Pre-validate every entry against current settings before applying the batch sequentially.
      foreach (var (k, v) in pairs)
      {
        var checkArgs = new JsonObject { ["dryRun"] = true };
        await IntentAsync("photos.settings.set", "settings.set", Array.Empty<string>(), new JsonObject { ["key"] = k, ["value"] = v?.DeepClone() }, checkArgs, token, surface: "settings").ConfigureAwait(false);
      }

      if (IsDryRun(arguments))
      {
        return new JsonObject
        {
          ["changeId"] = null,
          ["summary"] = $"Dry run: {pairs.Count} setting(s) validated.",
          ["dryRun"] = true,
        };
      }

      return await RunIdempotentAsync("photos.settings.set", arguments, async ct =>
      {
        var group = $"settings_batch_{Guid.NewGuid():N}";
        string? lastChangeId = null;
        foreach (var (k, v) in pairs)
        {
          var one = await IntentAsync("photos.settings.set", "settings.set", Array.Empty<string>(), new JsonObject { ["key"] = k, ["value"] = v?.DeepClone() }, new JsonObject(), ct, surface: "settings", group: group).ConfigureAwait(false);
          lastChangeId = one["changeId"]?.GetValue<string>() ?? lastChangeId;
        }

        return new JsonObject
        {
          ["changeId"] = lastChangeId ?? group,
          ["summary"] = $"Updated {pairs.Count} setting(s).",
          ["dryRun"] = false,
        };
      }, token).ConfigureAwait(false);
    }

    var key = Optional(arguments, "key") ?? throw new CapabilityProblem("key is required (or pass settings, schoolCalendarIcs, schoolBreaks, detailedMapsAutomatic, or updates).", field: "key");
    if (!arguments.ContainsKey("value"))
    {
      throw new CapabilityProblem("value is required when key is provided.", field: "value");
    }

    return await IntentAsync(
        "photos.settings.set",
        "settings.set",
        Array.Empty<string>(),
        new JsonObject { ["key"] = key, ["value"] = arguments["value"]?.DeepClone() },
        arguments,
        token,
        surface: "settings").ConfigureAwait(false);
  }

  private Task<JsonObject> PacksInstallAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.packs.install", arguments, async ct =>
      {
        var action = Optional(arguments, "action") ?? "installFeature";
        var dryRun = IsDryRun(arguments);
        switch (action)
        {
          case "installFeature":
          {
            var featureId = Optional(arguments, "featureId") ?? throw new CapabilityProblem("featureId is required when action is installFeature.", field: "featureId");
            var regions = OptionalStrings(arguments, "regions", maxItems: 100);
            await RequirePackFeatureExistsAsync(featureId, ct).ConfigureAwait(false);
            if (dryRun)
            {
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: pack feature '{featureId}' is valid and ready to install.",
                ["dryRun"] = true,
              };
            }

            var body = new JsonObject();
            if (regions is { Count: > 0 })
            {
              body["regions"] = new JsonArray(regions.Select(r => (JsonNode)r).ToArray());
            }

            await PostAsync($"/api/app/setup/features/{Uri.EscapeDataString(featureId)}/install", body, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = featureId,
              ["summary"] = $"Started installing pack feature '{featureId}'.",
              ["dryRun"] = false,
            };
          }
          case "checkNode":
          {
            if (dryRun)
            {
              _ = await GetAsync("/api/app/setup/status", ct).ConfigureAwait(false);
              return new JsonObject { ["changeId"] = null, ["summary"] = "Dry run: Minnex Node pack status would be re-checked.", ["dryRun"] = true };
            }

            await PostAsync("/api/app/setup/check", new JsonObject(), ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = "setup_check", ["summary"] = "Re-checked Minnex Node and installed packs.", ["dryRun"] = false };
          }
          case "downloadDetailedMaps":
          {
            if (dryRun)
            {
              _ = await GetAsync("/api/app/maps/detail", ct).ConfigureAwait(false);
              return new JsonObject { ["changeId"] = null, ["summary"] = "Dry run: offered detailed map areas would be downloaded.", ["dryRun"] = true };
            }

            await PostAsync("/api/app/maps/detail/download", new JsonObject(), ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = "detailed_maps_download", ["summary"] = "Started downloading offered detailed map areas.", ["dryRun"] = false };
          }
          case "setLocation":
          {
            var locKey = Optional(arguments, "locationKey") ?? throw new CapabilityProblem("locationKey ('data' or 'packs') is required when action is setLocation.", field: "locationKey");
            var locPath = Optional(arguments, "locationPath") ?? throw new CapabilityProblem("locationPath is required when action is setLocation.", field: "locationPath");
            var checkedLoc = await PostAsync("/api/app/setup/check-location", new JsonObject { ["key"] = locKey, ["path"] = locPath }, ct).ConfigureAwait(false);
            if (checkedLoc["writable"]?.GetValueKind() == JsonValueKind.False)
            {
              throw new CapabilityProblem(checkedLoc["reason"]?.GetValue<string>() ?? "Target location is not writable.", field: "locationPath");
            }

            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: {locKey} location '{locPath}' is valid.", ["dryRun"] = true };
            }

            await PostAsync("/api/app/setup/locations", new JsonObject { ["key"] = locKey, ["path"] = locPath }, ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = $"location_{locKey}", ["summary"] = $"Updated {locKey} location to '{locPath}'.", ["dryRun"] = false };
          }
          case "completeOnboarding":
          {
            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = "Dry run: first-run onboarding would be marked complete.", ["dryRun"] = true };
            }

            await PostAsync("/api/app/setup/complete", new JsonObject(), ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = "setup_complete", ["summary"] = "Marked first-run onboarding complete.", ["dryRun"] = false };
          }
          default:
            throw new CapabilityProblem($"Unknown packs.install action '{action}'.", field: "action");
        }
      }, token);

  private Task<JsonObject> PacksCancelAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.packs.cancel", arguments, async ct =>
      {
        var dryRun = IsDryRun(arguments);
        if (OptionalBool(arguments, "declineDetailedMaps") == true)
        {
          if (dryRun)
          {
            return new JsonObject { ["changeId"] = null, ["summary"] = "Dry run: offered detailed map areas would be declined.", ["dryRun"] = true };
          }

          await PostAsync("/api/app/maps/detail/decline", new JsonObject(), ct).ConfigureAwait(false);
          return new JsonObject { ["changeId"] = "detailed_maps_decline", ["summary"] = "Declined offered detailed map areas.", ["dryRun"] = false };
        }

        var featureId = Optional(arguments, "featureId") ?? throw new CapabilityProblem("featureId is required unless declineDetailedMaps is true.", field: "featureId");
        var regions = OptionalStrings(arguments, "regions", maxItems: 100);
        await RequirePackFeatureExistsAsync(featureId, ct).ConfigureAwait(false);
        if (dryRun)
        {
          return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: download for pack feature '{featureId}' would be cancelled.", ["dryRun"] = true };
        }

        var body = new JsonObject();
        if (regions is { Count: > 0 })
        {
          body["regions"] = new JsonArray(regions.Select(r => (JsonNode)r).ToArray());
        }

        await PostAsync($"/api/app/setup/features/{Uri.EscapeDataString(featureId)}/cancel", body, ct).ConfigureAwait(false);
        return new JsonObject { ["changeId"] = featureId, ["summary"] = $"Cancelled download for pack feature '{featureId}'.", ["dryRun"] = false };
      }, token);

  private Task<JsonObject> PacksRemoveAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.packs.remove", arguments, async ct =>
      {
        var featureId = Required(arguments, "featureId");
        var regions = OptionalStrings(arguments, "regions", maxItems: 100);
        await RequirePackFeatureExistsAsync(featureId, ct).ConfigureAwait(false);
        if (IsDryRun(arguments))
        {
          return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: installed pack feature '{featureId}' would be removed.", ["dryRun"] = true };
        }

        var qs = regions is { Count: > 0 }
            ? "?" + string.Join('&', regions.Select(r => $"region={Uri.EscapeDataString(r)}"))
            : string.Empty;
        await DeleteAsync($"/api/app/setup/features/{Uri.EscapeDataString(featureId)}{qs}", ct).ConfigureAwait(false);
        return new JsonObject { ["changeId"] = featureId, ["summary"] = $"Removed pack feature '{featureId}'.", ["dryRun"] = false };
      }, token);

  private static void ValidateUpdatesPayload(JsonObject updatesObj)
  {
    if (updatesObj.Count == 0)
    {
      throw new CapabilityProblem("updates must specify enabled, channel, or checkNow.", field: "updates");
    }

    foreach (var (key, val) in updatesObj)
    {
      switch (key)
      {
        case "enabled":
        case "checkNow":
          if (val is not null && val.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
          {
            throw new CapabilityProblem($"updates.{key} must be a boolean.", field: "updates");
          }

          break;
        case "channel":
          if (val is not null && (val.GetValueKind() != JsonValueKind.String || val.GetValue<string>() is not ("latest" or "beta")))
          {
            throw new CapabilityProblem("updates.channel must be latest or beta.", field: "updates");
          }

          break;
        default:
          throw new CapabilityProblem($"updates.{key} is not a supported field (allowed: enabled, channel, checkNow).", field: "updates");
      }
    }
  }

  private static string NormalizePairingCode(string rawCode) =>
      new(rawCode.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

  private async Task RequireComputeNodeExistsAsync(string nodeId, CancellationToken token)
  {
    var status = await GetAsync("/api/app/network/status", token).ConfigureAwait(false);
    var nodes = (status["computePool"]?["nodes"] as JsonArray ?? status["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
    if (!nodes.Any(n => string.Equals(n["id"]?.GetValue<string>(), nodeId, StringComparison.Ordinal)))
    {
      throw new CapabilityProblem($"Compute Node '{nodeId}' was not found.", "not_found", field: "nodeId");
    }
  }

  private async Task RequirePackFeatureExistsAsync(string featureId, CancellationToken token)
  {
    var onboarding = await GetAsync("/api/app/setup/onboarding", token).ConfigureAwait(false);
    var features = (onboarding["features"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
    if (!features.Any(f => string.Equals(f["id"]?.GetValue<string>(), featureId, StringComparison.Ordinal)))
    {
      throw new CapabilityProblem($"Unknown pack feature '{featureId}'. Use photos.packs.list.", "not_found", field: "featureId");
    }
  }

  private Task<JsonObject> NetworksUpdateAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.networks.update", arguments, async ct =>
      {
        var action = Required(arguments, "action");
        var dryRun = IsDryRun(arguments);
        switch (action)
        {
          case "access":
          {
            var enabled = OptionalBool(arguments, "enabled") ?? throw new CapabilityProblem("enabled (true or false) is required when action is access.", field: "enabled");
            int? port = arguments["port"] is not null ? Number(arguments, "port", 0, 1024, 65535) : null;
            var bind = Optional(arguments, "bindAddress");
            var allowEdits = OptionalBool(arguments, "allowEdits");
            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: network access would be {(enabled ? "enabled" : "disabled")}.", ["dryRun"] = true };
            }

            var body = new JsonObject { ["enabled"] = enabled };
            if (port is { } p)
            {
              body["port"] = p;
            }

            if (bind is not null)
            {
              body["bindAddress"] = bind;
            }

            if (allowEdits is { } ae)
            {
              body["allowEdits"] = ae;
            }

            await PostAsync("/api/app/network/access", body, ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = $"network_access_{enabled}", ["summary"] = $"Network access {(enabled ? "enabled" : "disabled")}.", ["dryRun"] = false };
          }
          case "computerName":
          {
            var name = Optional(arguments, "name") ?? throw new CapabilityProblem("name is required when action is computerName.", field: "name");
            if (name.Length > 64)
            {
              throw new CapabilityProblem("Computer name must be 1 to 64 characters.", field: "name");
            }

            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: computer display name would be set to '{name}'.", ["dryRun"] = true };
            }

            var updated = await PostAsync("/api/app/network/computer-name", new JsonObject { ["name"] = name }, ct).ConfigureAwait(false);
            var savedName = updated["computerName"]?.GetValue<string>() ?? name;
            return new JsonObject { ["changeId"] = "computer_name", ["summary"] = $"Computer display name set to '{savedName}'.", ["dryRun"] = false };
          }
          case "createPairing":
          {
            var usageMode = Optional(arguments, "usageMode");
            var allowEdits = OptionalBool(arguments, "allowEdits");
            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = "Dry run: a new 8-character viewer pairing session would be created.", ["dryRun"] = true };
            }

            var body = new JsonObject();
            if (!string.IsNullOrWhiteSpace(usageMode))
            {
              body["usageMode"] = usageMode;
            }

            if (allowEdits is { } ae)
            {
              body["allowEdits"] = ae;
            }

            var session = await PostAsync("/api/app/network/pair", body, ct).ConfigureAwait(false);
            var pairId = session["pairing"]?["id"]?.GetValue<string>() ?? "pair_session";
            return new JsonObject
            {
              ["changeId"] = pairId,
              ["summary"] = "Created viewer pairing session.",
              ["dryRun"] = false,
              ["pairing"] = session["pairing"]?.DeepClone(),
            };
          }
          case "closePairing":
          {
            var inviteId = Optional(arguments, "inviteId") ?? throw new CapabilityProblem("inviteId is required when action is closePairing.", field: "inviteId");
            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: pairing invite '{inviteId}' would be closed.", ["dryRun"] = true };
            }

            await PostAsync($"/api/app/network/pair/{Uri.EscapeDataString(inviteId)}/close", new JsonObject(), ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = inviteId, ["summary"] = $"Closed pairing invite '{inviteId}'.", ["dryRun"] = false };
          }
          case "redeemPairing":
          {
            var code = Optional(arguments, "code") ?? throw new CapabilityProblem("code is required when action is redeemPairing.", field: "code");
            if (NormalizePairingCode(code).Length != 8)
            {
              throw new CapabilityProblem("Enter the 8-character pairing code shown on the host computer.", field: "code");
            }

            throw new CapabilityProblem("Device pairing is managed exclusively by Minnex Node (/pair/redeem).", "pairing_authority_retired");
          }
          case "revokeDevice":
          {
            var deviceId = Optional(arguments, "deviceId") ?? throw new CapabilityProblem("deviceId is required when action is revokeDevice.", field: "deviceId");
            if (dryRun)
            {
              var status = await GetAsync("/api/app/network/status", ct).ConfigureAwait(false);
              var devices = (status["devices"] as JsonArray ?? status["pairedDevices"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
              if (!devices.Any(d => string.Equals(d["id"]?.GetValue<string>(), deviceId, StringComparison.Ordinal)))
              {
                throw new CapabilityProblem($"Paired device '{deviceId}' was not found.", "not_found", field: "deviceId");
              }

              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: paired device '{deviceId}' would be revoked.", ["dryRun"] = true };
            }

            await DeleteAsync($"/api/app/network/devices/{Uri.EscapeDataString(deviceId)}", ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = deviceId, ["summary"] = $"Revoked paired device '{deviceId}'.", ["dryRun"] = false };
          }
          case "pairNode":
          {
            var compName = Optional(arguments, "name") ?? throw new CapabilityProblem("name (remote computer name) is required when action is pairNode.", field: "name");
            var ip = Optional(arguments, "ipAddress") ?? throw new CapabilityProblem("ipAddress is required when action is pairNode.", field: "ipAddress");
            var code = Optional(arguments, "code") ?? throw new CapabilityProblem("code is required when action is pairNode.", field: "code");
            if (NormalizePairingCode(code).Length != 8)
            {
              throw new CapabilityProblem("Enter the 8-character pairing code shown on the remote Node.", field: "code");
            }

            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: compute Node '{compName}' ({ip}) would be paired.", ["dryRun"] = true };
            }

            var body = new JsonObject { ["computerName"] = compName, ["ipAddress"] = ip, ["code"] = code };
            if (Optional(arguments, "hardwareModel") is { } hm)
            {
              body["hardwareModel"] = hm;
            }

            if (Optional(arguments, "hardwareCapacity") is { } hc)
            {
              body["hardwareCapacity"] = hc;
            }

            var paired = await PostAsync("/api/app/network/nodes/pair", body, ct).ConfigureAwait(false);
            var nodeId = paired["node"]?["id"]?.GetValue<string>() ?? "node";
            return new JsonObject { ["changeId"] = nodeId, ["summary"] = $"Paired compute Node '{compName}' ({nodeId}).", ["dryRun"] = false };
          }
          case "toggleNode":
          {
            var nodeId = Optional(arguments, "nodeId") ?? throw new CapabilityProblem("nodeId is required when action is toggleNode.", field: "nodeId");
            var enabled = OptionalBool(arguments, "enabled") ?? throw new CapabilityProblem("enabled (true or false) is required when action is toggleNode.", field: "enabled");
            if (dryRun)
            {
              await RequireComputeNodeExistsAsync(nodeId, ct).ConfigureAwait(false);
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: compute Node '{nodeId}' would be {(enabled ? "enabled" : "disabled")}.", ["dryRun"] = true };
            }

            await PostAsync($"/api/app/network/nodes/{Uri.EscapeDataString(nodeId)}/toggle", new JsonObject { ["enabled"] = enabled }, ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = nodeId, ["summary"] = $"Compute Node '{nodeId}' {(enabled ? "enabled" : "disabled")}.", ["dryRun"] = false };
          }
          case "removeNode":
          {
            var nodeId = Optional(arguments, "nodeId") ?? throw new CapabilityProblem("nodeId is required when action is removeNode.", field: "nodeId");
            if (string.Equals(nodeId, NetworkDevicesService.ThisComputerNodeId, StringComparison.Ordinal))
            {
              throw new CapabilityProblem("This computer's built-in Node cannot be removed.", field: "nodeId");
            }

            if (dryRun)
            {
              await RequireComputeNodeExistsAsync(nodeId, ct).ConfigureAwait(false);
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: compute Node '{nodeId}' would be removed.", ["dryRun"] = true };
            }

            await DeleteAsync($"/api/app/network/nodes/{Uri.EscapeDataString(nodeId)}", ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = nodeId, ["summary"] = $"Removed compute Node '{nodeId}'.", ["dryRun"] = false };
          }
          case "computePause":
          {
            var mode = Optional(arguments, "mode") ?? throw new CapabilityProblem("mode is required when action is computePause.", field: "mode");
            if (mode is not ("1h" or "indefinite" or "until-resumed" or "resume" or "none"))
            {
              throw new CapabilityProblem("mode must be one of: 1h, indefinite, until-resumed, resume, none.", field: "mode");
            }

            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: compute pause mode would be set to '{mode}'.", ["dryRun"] = true };
            }

            await PostAsync("/api/app/network/compute/pause", new JsonObject { ["mode"] = mode }, ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = $"compute_pause_{mode}", ["summary"] = $"Set compute pause mode to '{mode}'.", ["dryRun"] = false };
          }
          case "remoteJobs":
          case "autostart":
          case "tray":
          {
            var enabled = OptionalBool(arguments, "enabled") ?? throw new CapabilityProblem($"enabled (true or false) is required when action is {action}.", field: "enabled");
            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: {action} would be set to {enabled.ToString().ToLowerInvariant()}.", ["dryRun"] = true };
            }

            var route = action switch
            {
              "remoteJobs" => "/api/app/network/compute/remote-jobs",
              "autostart" => "/api/app/network/compute/autostart",
              _ => "/api/app/network/compute/tray",
            };
            await PostAsync(route, new JsonObject { ["enabled"] = enabled }, ct).ConfigureAwait(false);
            return new JsonObject { ["changeId"] = $"compute_{action}_{enabled}", ["summary"] = $"Updated {action} to {enabled.ToString().ToLowerInvariant()}.", ["dryRun"] = false };
          }
          case "syncNodePacks":
          {
            var nodeId = Optional(arguments, "nodeId") ?? throw new CapabilityProblem("nodeId is required when action is syncNodePacks.", field: "nodeId");
            if (string.Equals(nodeId, NetworkDevicesService.ThisComputerNodeId, StringComparison.Ordinal))
            {
              throw new CapabilityProblem("This computer's models are managed in Settings -> AI & models.", field: "nodeId");
            }

            if (dryRun)
            {
              await RequireComputeNodeExistsAsync(nodeId, ct).ConfigureAwait(false);
              return new JsonObject { ["changeId"] = null, ["summary"] = $"Dry run: active AI vision packs would be synced to compute Node '{nodeId}'.", ["dryRun"] = true };
            }

            var synced = await PostAsync($"/api/app/network/nodes/{Uri.EscapeDataString(nodeId)}/sync-packs", new JsonObject(), ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = $"sync_packs_{nodeId}",
              ["summary"] = synced["message"]?.GetValue<string>() ?? $"Synced AI vision packs to compute Node '{nodeId}'.",
              ["dryRun"] = false,
              ["syncState"] = synced["syncState"]?.DeepClone(),
              ["requestedPacks"] = synced["requestedPacks"]?.DeepClone(),
              ["installedPacks"] = synced["installedPacks"]?.DeepClone(),
              ["startedPacks"] = synced["startedPacks"]?.DeepClone(),
            };
          }
          case "openDashboard":
          {
            if (dryRun)
            {
              return new JsonObject { ["changeId"] = null, ["summary"] = "Dry run: local Minnex Node browser dashboard would be opened.", ["dryRun"] = true };
            }

            var opened = await PostAsync("/api/app/network/compute/dashboard", new JsonObject(), ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = "open_node_dashboard",
              ["summary"] = opened["message"]?.GetValue<string>() ?? "Opened Minnex Node dashboard.",
              ["dryRun"] = false,
              ["dashboardUrl"] = opened["dashboardUrl"]?.DeepClone(),
            };
          }
          default:
            throw new CapabilityProblem($"Unknown networks.update action '{action}'.", field: "action");
        }
      }, token);

  private Task<JsonObject> BackendsUpdateAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.backends.update", arguments, async ct =>
      {
        var action = Required(arguments, "action");
        var dryRun = IsDryRun(arguments);
        switch (action)
        {
          case "discover":
          {
            if (dryRun)
            {
              _ = await GetAsync("/api/app/setup/backends", ct).ConfigureAwait(false);
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = "Dry run: local inference ports 11434, 1234, 8080, and 8000 would be scanned.",
                ["dryRun"] = true,
              };
            }

            var discovered = await PostAsync("/api/app/setup/backends/discover", new JsonObject(), ct).ConfigureAwait(false);
            var count = (discovered["items"] as JsonArray)?.Count ?? 0;
            return new JsonObject
            {
              ["changeId"] = "backends_discover",
              ["summary"] = $"Scanned local inference ports and found {count} server(s).",
              ["dryRun"] = false,
              ["discovered"] = discovered["items"]?.DeepClone() ?? new JsonArray(),
            };
          }
          case "add":
          {
            var rawUrl = Optional(arguments, "url") ?? throw new CapabilityProblem("url is required when action is add.", field: "url");
            var rawType = Optional(arguments, "type") ?? "openai";
            var rawLabel = Optional(arguments, "label");
            var rawKey = Optional(arguments, "apiKey");
            long? concurrency = arguments["concurrency"] is not null ? Number(arguments, "concurrency", 1, 1, (int)NodeInferenceEngineManager.MaxConcurrency) : null;
            var candidate = new AddInferenceBackendInput(rawUrl, rawType, rawLabel, rawKey, concurrency);
            if (!NodeInferenceEngineManager.TryValidateAddInput(
                candidate,
                out var normalizedUrl,
                out var normalizedType,
                out var normalizedLabel,
                out var normalizedKey,
                out var validatedConcurrency,
                out _,
                out var errField,
                out var errMsg))
            {
              throw new CapabilityProblem(errMsg, "invalid_input", field: errField);
            }

            if (dryRun)
            {
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: OpenAI-compatible server '{normalizedLabel}' ({normalizedUrl}) is valid and ready to register.",
                ["dryRun"] = true,
              };
            }

            var body = new JsonObject
            {
              ["url"] = normalizedUrl,
              ["type"] = normalizedType,
              ["label"] = normalizedLabel,
            };
            if (normalizedKey is not null)
            {
              body["apiKey"] = normalizedKey;
            }

            if (validatedConcurrency is { } limit)
            {
              body["concurrency"] = limit;
            }

            var created = await PostAsync("/api/app/setup/backends", body, ct).ConfigureAwait(false);
            var backendObj = created["backend"] as JsonObject;
            var createdId = backendObj?["id"]?.GetValue<string>() ?? "backend";
            return new JsonObject
            {
              ["changeId"] = createdId,
              ["summary"] = $"Added inference server '{backendObj?["label"]?.GetValue<string>() ?? normalizedLabel}' ({createdId}).",
              ["dryRun"] = false,
              ["backend"] = backendObj?.DeepClone(),
            };
          }
          case "remove":
          {
            var backendId = Optional(arguments, "backendId") ?? throw new CapabilityProblem("backendId is required when action is remove.", field: "backendId");
            if (dryRun)
            {
              var snapshot = await GetAsync("/api/app/setup/backends", ct).ConfigureAwait(false);
              if (snapshot["reachable"]?.GetValueKind() == JsonValueKind.True)
              {
                var items = (snapshot["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
                if (!items.Any(b => string.Equals(b["id"]?.GetValue<string>(), backendId, StringComparison.Ordinal)))
                {
                  throw new CapabilityProblem($"Inference server '{backendId}' was not found.", "not_found", field: "backendId");
                }
              }

              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: inference server '{backendId}' would be removed.",
                ["dryRun"] = true,
              };
            }

            await DeleteAsync($"/api/app/setup/backends/{Uri.EscapeDataString(backendId)}", ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = backendId,
              ["summary"] = $"Removed inference server '{backendId}'.",
              ["dryRun"] = false,
            };
          }
          case "route":
          {
            var routeKind = Optional(arguments, "routeKind") ?? throw new CapabilityProblem("routeKind ('auto' or 'url') is required when action is route.", field: "routeKind");
            var functionId = Optional(arguments, "functionId") ?? NodeInferenceEngineManager.DefaultVlmFunctionId;
            string? backendId = null;
            string? model = null;
            int? concurrency = arguments["concurrency"] is not null ? Number(arguments, "concurrency", 1, 1, (int)NodeInferenceEngineManager.MaxConcurrency) : null;
            if (routeKind == "url")
            {
              backendId = Optional(arguments, "backendId") ?? throw new CapabilityProblem("backendId is required when routeKind is 'url'.", field: "backendId");
              model = Optional(arguments, "model") ?? throw new CapabilityProblem("model is required when routeKind is 'url'.", field: "model");
            }

            if (dryRun)
            {
              var snapshot = await GetAsync("/api/app/setup/backends", ct).ConfigureAwait(false);
              if (routeKind == "url" && snapshot["reachable"]?.GetValueKind() == JsonValueKind.True)
              {
                var items = (snapshot["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
                if (!items.Any(b => string.Equals(b["id"]?.GetValue<string>(), backendId, StringComparison.Ordinal)))
                {
                  throw new CapabilityProblem($"Inference server '{backendId}' was not found.", "not_found", field: "backendId");
                }
              }

              var routeDesc = routeKind == "auto" ? "automatic routing" : $"{backendId} ({model})";
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: function '{functionId}' would use {routeDesc}.",
                ["dryRun"] = true,
              };
            }

            var routeObj = new JsonObject { ["kind"] = routeKind };
            if (routeKind == "url")
            {
              routeObj["backend"] = backendId;
              routeObj["model"] = model;
              if (concurrency is { } limit)
              {
                routeObj["concurrency"] = limit;
              }
            }

            var updated = await PutJsonAsync("/api/app/setup/routes", new JsonObject
            {
              ["functionId"] = functionId,
              ["route"] = routeObj,
            }, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = $"route_{functionId}",
              ["summary"] = routeKind == "auto"
                  ? $"Reset '{functionId}' to automatic model routing."
                  : $"Routed '{functionId}' to '{model}' on '{backendId}'.",
              ["dryRun"] = false,
              ["routes"] = updated["routes"]?.DeepClone(),
            };
          }
          default:
            throw new CapabilityProblem($"Unknown backends.update action '{action}'.", field: "action");
        }
      }, token);

  private Task<JsonObject> StoragesMaintainAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.storages.maintain", arguments, async ct =>
      {
        var action = Required(arguments, "action");
        var dryRun = IsDryRun(arguments);
        if (!dryRun && OptionalBool(arguments, "confirm") != true)
        {
          throw new CapabilityProblem(
              $"Destructive storage action '{action}' requires confirm: true (or dryRun: true to preview without deleting data).",
              "invalid_input",
              field: "confirm",
              hint: "Pass {\"confirm\": true} to execute, or {\"dryRun\": true} to preview.");
        }

        if (dryRun)
        {
          var folders = await GetAsync("/api/app/library-folders", ct).ConfigureAwait(false);
          var summary = action switch
          {
            "deleteThumbnails" => "Dry run: cached thumbnails and display renditions would be deleted and regenerated in the background.",
            "resetLibrary" => "Dry run: active library database and thumbnail cache would be reset while keeping original photo files untouched.",
            _ => throw new CapabilityProblem($"Unknown storage maintenance action '{action}'.", field: "action"),
          };
          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = summary,
            ["dryRun"] = true,
            ["folders"] = folders.DeepClone(),
          };
        }

        return action switch
        {
          "deleteThumbnails" => await ExecuteDeleteThumbnailsAsync(ct).ConfigureAwait(false),
          "resetLibrary" => await ExecuteResetLibraryAsync(ct).ConfigureAwait(false),
          _ => throw new CapabilityProblem($"Unknown storage maintenance action '{action}'.", field: "action"),
        };
      }, token);

  private async Task<JsonObject> ExecuteDeleteThumbnailsAsync(CancellationToken token)
  {
    var deleted = await PostAsync("/api/app/library-folders/thumbnails/delete", new JsonObject(), token).ConfigureAwait(false);
    var files = deleted["deletedFiles"]?.GetValue<int>() ?? 0;
    var failed = deleted["failedFiles"]?.GetValue<int>() ?? 0;
    var summary = failed > 0
        ? $"Deleted {files} cached thumbnail file(s) ({failed} could not be deleted) and queued regeneration."
        : $"Deleted {files} cached thumbnail file(s) and queued regeneration.";
    return new JsonObject
    {
      ["changeId"] = $"delete_thumbnails_{files.ToString(CultureInfo.InvariantCulture)}",
      ["summary"] = summary,
      ["dryRun"] = false,
      ["deletedFiles"] = files,
      ["failedFiles"] = failed,
      ["deletedBytes"] = deleted["deletedBytes"]?.DeepClone() ?? 0,
      ["queuedItems"] = deleted["queuedItems"]?.DeepClone() ?? 0,
      ["folders"] = deleted["folders"]?.DeepClone(),
    };
  }

  private async Task<JsonObject> ExecuteResetLibraryAsync(CancellationToken token)
  {
    var reset = await PostAsync("/api/app/library-folders/reset", new JsonObject(), token).ConfigureAwait(false);
    ClearIdempotencyCache();
    var cacheKey = reset["cacheKey"]?.GetValue<string>() ?? "library_reset";
    return new JsonObject
    {
      ["changeId"] = cacheKey,
      ["summary"] = "Reset the active library database and thumbnail cache; original source files remain untouched.",
      ["dryRun"] = false,
      ["folders"] = reset["folders"]?.DeepClone(),
    };
  }
}
