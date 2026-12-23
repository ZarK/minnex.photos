// Import, folder watching, track import, and pipeline job capabilities across `read` and `import`.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.Stories;

namespace Minnex.Photos.Sidecar;

internal sealed partial class PhotoCapabilities
{
  private static readonly JobControl[] JobControls =
  {
    new("pause", "Pause a job", "Pause a job that runs or waits to start. photos.jobs.resume picks it up where it stopped.", "paused", "is paused.", "is paused already.", new[] { "pending", "running", "queued" }, new[] { "paused" }),
    new("resume", "Resume a job", "Resume a paused job.", "resumed", "runs again.", "runs already.", new[] { "paused" }, new[] { "resuming", "running", "pending", "queued" }),
    new("cancel", "Cancel a job", "Cancel a job. What it finished stays. A cancelled job cannot be resumed.", "cancelled", "is being cancelled.", "is cancelled already.", new[] { "pending", "running", "paused", "resuming", "cancelling", "queued" }, new[] { "cancelled" }),
  };

  private IEnumerable<PhotoCapability> ImportReads()
  {
    yield return Read(
        "photos.folders.list",
        "List imported and watched folders",
        "List source folders imported into the library (with watch cadence, holding counts, and cloud-download plan when sourceFolderId is supplied), plus library storage paths and supported media/track formats.",
        WithPagingFields(new JsonObject
        {
          ["sourceFolderId"] = String("Optional source folder id to inspect subfolder holdings and cloud download plan."),
          ["folderKey"] = String("Optional subfolder key within sourceFolderId for holding breakdown."),
          ["includeFormats"] = ScalarSchema("boolean", "Include supported photo, video, workout, and location file formats."),
        }),
        Array.Empty<string>(),
        FoldersListAsync,
        ImportsAndJobsTag,
        PagedSchema(GenericRecordSchema(), withTotal: true, extraProperties: new JsonObject
        {
          ["holding"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["downloadPlan"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["libraryFolders"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["formats"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }));

    yield return Read(
        "photos.imports.problems",
        "List import problems",
        "List unreadable or failed files, unreachable source drives, and remaining disk space for an import job.",
        WithPagingFields(new JsonObject
        {
          ["jobId"] = String("Import job id, from photos.jobs.list."),
        }),
        new[] { "jobId" },
        ImportProblemsAsync,
        ImportsAndJobsTag,
        PagedSchema(GenericRecordSchema(), withTotal: true, extraProperties: new JsonObject
        {
          ["jobId"] = ScalarSchema("string"),
          ["failuresSkipped"] = ScalarSchema("boolean"),
          ["unreachableFolders"] = ArrayOf(GenericRecordSchema()),
          ["freeBytes"] = NullableInteger(),
        }));

    yield return Read(
        "photos.jobs.list",
        "List jobs",
        "List the jobs of the library, newest first: imports, exports and background work, with their state, or pass jobId for detailed subtasks and events.",
        WithPagingFields(new JsonObject
        {
          ["jobId"] = String("Optional job id to include detailed job state, subtasks, and recent log events."),
          ["includeWork"] = ScalarSchema("boolean", "Include active background work lines as shown on the Activity page."),
        }),
        Array.Empty<string>(),
        JobsAsync,
        ImportsAndJobsTag,
        JobsListOutputSchema());
  }

  private IEnumerable<PhotoCapability> ImportWrites()
  {
    yield return new PhotoCapability(
        "photos.imports.start",
        "Add a folder",
        "Add the photos in one or more folders on this computer to the library. The engine reads them in the background: follow the job with photos.jobs.list. dryRun checks the folders and adds nothing.",
        WithWriteFields(new JsonObject
        {
          ["folder"] = String("The absolute path of a folder on this computer."),
          ["folders"] = StringArraySchema("An absolute folder path on this computer.", "Optional list of folders when adding multiple folders in one import.", minItems: 1),
          ["online"] = ScalarSchema("boolean", "Allow external weather lookup during import (default false)."),
          ["speed"] = EnumSchema("How hard the computer works during import.", "gently", "normal", "fast"),
          ["timeZone"] = String("Optional IANA time zone for timestamps without an offset."),
          ["importAlbums"] = ScalarSchema("boolean", "Materialize albums found in imported folders."),
          ["importFavorites"] = ScalarSchema("boolean", "Mark favorites from exported libraries (Apple Photos osxphotos)."),
        }),
        Array.Empty<string>(),
        StartImportAsync,
        PhotoPermissionGroup.Import,
        ImportsAndJobsTag,
        WriteResultSchema()) { Write = true };

    yield return Write(
        "photos.folders.inspect",
        "Inspect a candidate folder before import",
        "Scan a candidate folder's file names and sizes to count photos, videos, workouts, location histories, duplicates already in the library, and unreadable files without importing them.",
        new JsonObject
        {
          ["folder"] = String("Absolute path of the folder on this computer to inspect."),
        },
        new[] { "folder" },
        FolderInspectAsync,
        PhotoPermissionGroup.Import,
        ImportsAndJobsTag,
        WriteResultSchema(new JsonObject
        {
          ["dryRun"] = ScalarSchema("boolean"),
          ["look"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }),
        idempotent: true);

    yield return Write(
        "photos.imports.undo",
        "Preview or undo an import job",
        "Undo an import job (removing photos, workouts, and/or location histories it brought in that have no user edits, without touching source files on disk), or mark failed files skipped. dryRun returns the exact undo plan without removing anything.",
        new JsonObject
        {
          ["jobId"] = String("Import job id to preview or undo."),
          ["photos"] = ScalarSchema("boolean", "Remove imported photos without user edits (default true)."),
          ["workouts"] = ScalarSchema("boolean", "Remove workouts imported by this job (default true)."),
          ["locations"] = ScalarSchema("boolean", "Remove location histories imported by this job (default true)."),
          ["skipFailures"] = ScalarSchema("boolean", "When set, mark or unmark the import's failed files as skipped instead of undoing the import."),
        },
        new[] { "jobId" },
        ImportUndoAsync,
        PhotoPermissionGroup.Import,
        ImportsAndJobsTag,
        WriteResultSchema(new JsonObject
        {
          ["dryRun"] = ScalarSchema("boolean"),
          ["plan"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }),
        destructive: true);

    yield return Write(
        "photos.imports.speed",
        "Set import job speed",
        "Change the processing speed profile (gently, normal, or fast) of an import job.",
        new JsonObject
        {
          ["jobId"] = String("Import job id."),
          ["speed"] = EnumSchema("How hard the computer works.", "gently", "normal", "fast"),
        },
        new[] { "jobId", "speed" },
        ImportSpeedAsync,
        PhotoPermissionGroup.Import,
        ImportsAndJobsTag,
        WriteResultSchema(new JsonObject
        {
          ["dryRun"] = ScalarSchema("boolean"),
          ["speed"] = ScalarSchema("string"),
          ["profile"] = ScalarSchema("string"),
        }),
        idempotent: true);

    yield return Write(
        "photos.folders.watch",
        "Configure folder watching and source folder rules",
        "Enable or disable live/scheduled watching on an imported source folder, exclude or restore a source folder/subfolder, keep specific photos, answer returned Tidy photos, create smart albums from subfolder structure, or download cloud-only files.",
        new JsonObject
        {
          ["action"] = EnumSchema("Folder operation to perform.", "watch", "leaveOut", "keep", "keepPhotos", "answerReturned", "makeAlbums", "download"),
          ["sourceFolderId"] = String("Source folder id from photos.folders.list (required except for keepPhotos and answerReturned)."),
          ["folderKey"] = String("Optional relative subfolder key for leaveOut, keep, or makeAlbums."),
          ["every"] = NullableStringSchema("Watch cadence when action is watch: live, hourly, daily, weekly, or null to stop watching.", 32),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Photos to keep when action is keepPhotos.", minItems: 1),
          ["answer"] = EnumSchema("Choice when action is answerReturned.", "keep", "leave"),
        },
        new[] { "action" },
        FolderWatchAsync,
        PhotoPermissionGroup.Import,
        ImportsAndJobsTag);

    yield return Write(
        "photos.tracks.import",
        "Import workout and location track files",
        "Import GPX, FIT, TCX, CSV, or JSON workout routes and location history files or folders into the library.",
        new JsonObject
        {
          ["paths"] = StringArraySchema("An absolute file or folder path containing track or location history files.", "Files or folders to import.", minItems: 1, maxItems: 500),
          ["timeZone"] = String("Optional IANA time zone for track timestamps without an explicit offset."),
          ["name"] = String("Optional display name for the track import job."),
        },
        new[] { "paths" },
        TracksImportAsync,
        PhotoPermissionGroup.Import,
        ImportsAndJobsTag,
        WriteResultSchema(new JsonObject
        {
          ["dryRun"] = ScalarSchema("boolean"),
          ["trackFiles"] = ScalarSchema("integer"),
          ["locationFiles"] = ScalarSchema("integer"),
          ["locationJobId"] = NullableString(),
        }));

    foreach (var control in JobControls)
    {
      var supportsAll = control.Route is "pause" or "resume";
      var allDesc = control.Route == "pause"
          ? "When true, pause every pending and running job in one bounded operation."
          : "When true, resume every paused job in one bounded operation.";
      var allSummary = control.Route == "pause"
          ? "Pass all: true to pause every pending and running job."
          : "Pass all: true to resume every paused job.";
      var props = new JsonObject
      {
        ["id"] = String(supportsAll ? "The job id from photos.jobs.list (required unless all is true)." : "The job id, from photos.jobs.list."),
      };
      if (supportsAll)
      {
        props["all"] = ScalarSchema("boolean", allDesc);
      }

      yield return new PhotoCapability(
          $"photos.jobs.{control.Route}",
          control.Title,
          supportsAll ? $"{control.Description} {allSummary}" : control.Description,
          WithWriteFields(props),
          supportsAll ? Array.Empty<string>() : new[] { "id" },
          (arguments, token) => ControlJobAsync(control, arguments, token),
          PhotoPermissionGroup.Import,
          ImportsAndJobsTag,
          WriteResultSchema()) { Write = true, Idempotent = true, Destructive = control.Route == "cancel" };
    }

    yield return Write(
        "photos.jobs.rerun",
        "Rerun a pipeline job",
        "Create a rerun job for failed items, all items, or a single pipeline stage of an existing job.",
        new JsonObject
        {
          ["jobId"] = String("Existing job id from photos.jobs.list."),
          ["scope"] = EnumSchema("Items to rerun (default failed).", "failed", "all"),
          ["stage"] = String("Optional pipeline stage id to rerun."),
          ["name"] = String("Optional display name for the rerun job."),
        },
        new[] { "jobId" },
        JobRerunAsync,
        PhotoPermissionGroup.Import,
        ImportsAndJobsTag);
  }

  private async Task<JsonObject> FoldersListAsync(JsonObject arguments, CancellationToken token)
  {
    var raw = await GetAsync("/api/app/folders", token).ConfigureAwait(false);
    var list = (raw as JsonArray ?? raw["folders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var slice = list.Skip(offset).Take(limit).Select(f => f.DeepClone()).ToArray();
    var result = new JsonObject
    {
      ["total"] = list.Count,
      ["items"] = new JsonArray(slice),
      ["next"] = NextCursor(offset + slice.Length, list.Count),
      ["libraryFolders"] = await GetAsync("/api/app/library-folders", token).ConfigureAwait(false),
    };
    if (Optional(arguments, "sourceFolderId") is { } sourceFolderId)
    {
      var folderKey = Optional(arguments, "folderKey") ?? string.Empty;
      result["holding"] = await GetAsync($"/api/app/folders/holding?sourceFolderId={Uri.EscapeDataString(sourceFolderId)}&folderKey={Uri.EscapeDataString(folderKey)}", token).ConfigureAwait(false);
      result["downloadPlan"] = await GetAsync($"/api/app/folders/plan?sourceFolderId={Uri.EscapeDataString(sourceFolderId)}", token).ConfigureAwait(false);
    }

    if (OptionalBool(arguments, "includeFormats") == true)
    {
      result["formats"] = await GetAsync("/api/app/formats", token).ConfigureAwait(false);
    }

    return Content(result);
  }

  private async Task<JsonObject> ImportProblemsAsync(JsonObject arguments, CancellationToken token)
  {
    var jobId = Required(arguments, "jobId");
    var problems = await GetAsync($"/api/app/imports/{Uri.EscapeDataString(jobId)}/problems", token).ConfigureAwait(false);
    var files = (problems["files"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var slice = files.Skip(offset).Take(limit).Select(f => f.DeepClone()).ToArray();
    return Content(new JsonObject
    {
      ["jobId"] = jobId,
      ["total"] = problems["total"]?.DeepClone() ?? files.Count,
      ["failuresSkipped"] = problems["failuresSkipped"]?.DeepClone() ?? false,
      ["unreachableFolders"] = problems["unreachableFolders"]?.DeepClone() ?? new JsonArray(),
      ["freeBytes"] = problems["freeBytes"]?.DeepClone(),
      ["items"] = new JsonArray(slice),
      ["next"] = NextCursor(offset + slice.Length, files.Count),
    });
  }

  private async Task<JsonObject> JobsAsync(JsonObject arguments, CancellationToken token)
  {
    if (Optional(arguments, "jobId") is { } singleId)
    {
      var detail = await GetAsync($"/api/app/jobs/{Uri.EscapeDataString(singleId)}", token).ConfigureAwait(false);
      var subtasks = await GetAsync($"/api/app/jobs/{Uri.EscapeDataString(singleId)}/subtasks", token).ConfigureAwait(false);
      var log = await GetAsync($"/api/app/jobs/{Uri.EscapeDataString(singleId)}/log?limit={Limit(arguments).ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
      var job = detail["job"] as JsonObject ?? new JsonObject();
      var item = WithoutNulls(new JsonObject
      {
        ["id"] = job["jobId"]?.DeepClone() ?? singleId,
        ["name"] = job["name"]?.DeepClone(),
        ["type"] = job["type"]?.DeepClone(),
        ["state"] = job["state"]?.DeepClone(),
        ["createdAt"] = job["createdAt"]?.DeepClone(),
        ["folder"] = job["export"]?["targetFolder"]?.DeepClone(),
        ["subtasks"] = subtasks["subtasks"]?.DeepClone(),
        ["events"] = log["events"]?.DeepClone(),
        ["warnings"] = log["warnings"]?.DeepClone(),
      });
      return Content(new JsonObject { ["items"] = new JsonArray(item), ["next"] = null });
    }

    var jobs = ((await GetAsync("/api/app/jobs", token).ConfigureAwait(false))["jobs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var items = jobs.Skip(offset).Take(limit).Select(job => (JsonNode)WithoutNulls(new JsonObject
    {
      ["id"] = job["jobId"]?.DeepClone(),
      ["name"] = job["name"]?.DeepClone(),
      ["type"] = job["type"]?.DeepClone(),
      ["state"] = job["state"]?.DeepClone(),
      ["createdAt"] = job["createdAt"]?.DeepClone(),
      ["folder"] = job["export"]?["targetFolder"]?.DeepClone(),
    })).ToArray();
    var response = new JsonObject
    {
      ["items"] = new JsonArray(items),
      ["next"] = NextCursor(offset + items.Length, jobs.Count),
    };
    if (OptionalBool(arguments, "includeWork") == true)
    {
      response["work"] = await GetAsync("/api/app/work", token).ConfigureAwait(false);
    }

    return Content(response);
  }

  private async Task<JsonObject> StartImportAsync(JsonObject arguments, CancellationToken token)
  {
    var folders = new List<string>();
    if (Optional(arguments, "folder") is { } single)
    {
      folders.Add(single);
    }

    if (OptionalStrings(arguments, "folders") is { } many)
    {
      folders.AddRange(many);
    }

    if (folders.Count == 0)
    {
      throw new CapabilityProblem("folder (or folders) is required.", field: "folder");
    }

    var distinct = folders.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).Distinct(HostPaths.Comparer).ToArray();
    var speed = Optional(arguments, "speed");
    var timeZone = Optional(arguments, "timeZone");
    if (timeZone is not null && StoryTimeZones.Find(timeZone) is null)
    {
      throw new CapabilityProblem($"'{timeZone}' is not a valid time zone.", field: "timeZone");
    }

    if (IsDryRun(arguments))
    {
      foreach (var dir in distinct)
      {
        if (!Directory.Exists(dir))
        {
          throw new CapabilityProblem($"The folder '{dir}' does not exist on this computer.", "not_found", field: arguments["folders"] is not null ? "folders" : "folder");
        }
      }

      return new JsonObject
      {
        ["changeId"] = null,
        ["summary"] = distinct.Length == 1 ? $"The folder {distinct[0]} can be added." : $"{distinct.Length} folders can be added.",
        ["dryRun"] = true,
      };
    }

    var body = new JsonObject
    {
      ["folders"] = new JsonArray(distinct.Select(d => (JsonNode)d).ToArray()),
      ["online"] = OptionalBool(arguments, "online") ?? false,
    };
    if (speed is not null)
    {
      body["speed"] = speed;
    }

    if (timeZone is not null)
    {
      body["timeZone"] = timeZone;
    }

    if (OptionalBool(arguments, "importAlbums") is { } importAlbums)
    {
      body["importAlbums"] = importAlbums;
    }

    if (OptionalBool(arguments, "importFavorites") is { } importFavorites)
    {
      body["importFavorites"] = importFavorites;
    }

    if (Optional(arguments, "idempotencyKey") is { } key)
    {
      var cacheKey = $"{key}\n{body.ToJsonString()}";
      var first = startedImports.GetOrAdd(cacheKey, _ => new Lazy<Task<JsonObject>>(() => StartImportBodyOnceAsync(body, distinct, CancellationToken.None)));
      try
      {
        return (JsonObject)(await first.Value.ConfigureAwait(false)).DeepClone();
      }
      catch (CapabilityProblem)
      {
        startedImports.TryRemove(cacheKey, out _);
        throw;
      }
    }

    return await StartImportBodyOnceAsync(body, distinct, token).ConfigureAwait(false);
  }

  private async Task<JsonObject> StartImportBodyOnceAsync(JsonObject body, IReadOnlyList<string> folders, CancellationToken token)
  {
    var started = await PostAsync("/api/app/imports", body, token).ConfigureAwait(false);
    var job = started["jobId"]!.GetValue<string>();
    var label = folders.Count == 1 ? folders[0] : $"{folders.Count} folders";
    return new JsonObject { ["changeId"] = job, ["summary"] = $"Adding the photos in {label}: job {job}." };
  }

  private async Task<JsonObject> FolderInspectAsync(JsonObject arguments, CancellationToken token)
  {
    var folder = Required(arguments, "folder");
    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    if (!Directory.Exists(full))
    {
      throw new CapabilityProblem($"The folder '{full}' does not exist on this computer.", "not_found", field: "folder");
    }

    if (IsDryRun(arguments))
    {
      return new JsonObject
      {
        ["changeId"] = null,
        ["summary"] = $"Dry run: folder '{full}' exists and can be inspected.",
        ["dryRun"] = true,
        ["look"] = null,
      };
    }

    var look = await PostAsync("/api/app/folders/look", new JsonObject { ["path"] = full }, token).ConfigureAwait(false);
    var photos = look["photos"]?.GetValue<int>() ?? 0;
    var videos = look["videos"]?.GetValue<int>() ?? 0;
    var lookId = look["lookId"]?.GetValue<string>();
    return new JsonObject
    {
      ["changeId"] = lookId,
      ["summary"] = $"Inspected '{full}': {photos} photo(s) and {videos} video(s) found.",
      ["dryRun"] = false,
      ["look"] = look.DeepClone(),
    };
  }

  private Task<JsonObject> ImportUndoAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.imports.undo", arguments, async ct =>
      {
        var jobId = Required(arguments, "jobId");
        var dryRun = IsDryRun(arguments);
        if (OptionalBool(arguments, "skipFailures") is { } skipFailures)
        {
          if (dryRun)
          {
            _ = await GetAsync($"/api/app/imports/{Uri.EscapeDataString(jobId)}/problems", ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = null,
              ["summary"] = $"Dry run: failed files for import {jobId} would be {(skipFailures ? "marked skipped" : "listed again")}.",
              ["dryRun"] = true,
              ["plan"] = null,
            };
          }

          var skippedResp = skipFailures
              ? await PostAsync($"/api/app/imports/{Uri.EscapeDataString(jobId)}/failures-skipped", new JsonObject(), ct).ConfigureAwait(false)
              : await DeleteAsync($"/api/app/imports/{Uri.EscapeDataString(jobId)}/failures-skipped", ct).ConfigureAwait(false);
          return new JsonObject
          {
            ["changeId"] = jobId,
            ["summary"] = $"Failed files for import {jobId} {(skipFailures ? "marked skipped" : "restored for review")}.",
            ["dryRun"] = false,
            ["plan"] = skippedResp.DeepClone(),
          };
        }

        if (dryRun)
        {
          var plan = await GetAsync($"/api/app/imports/{Uri.EscapeDataString(jobId)}/undo", ct).ConfigureAwait(false);
          var count = plan["photos"]?.GetValue<int>() ?? 0;
          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: undoing import {jobId} would remove {count} photo(s).",
            ["dryRun"] = true,
            ["plan"] = plan.DeepClone(),
          };
        }

        var body = new JsonObject
        {
          ["photos"] = OptionalBool(arguments, "photos") ?? true,
          ["workouts"] = OptionalBool(arguments, "workouts") ?? true,
          ["locations"] = OptionalBool(arguments, "locations") ?? true,
        };
        var undone = await PostAsync($"/api/app/imports/{Uri.EscapeDataString(jobId)}/undo", body, ct).ConfigureAwait(false);
        var removed = undone["photos"]?.GetValue<int>() ?? 0;
        return new JsonObject
        {
          ["changeId"] = jobId,
          ["summary"] = $"Undid import {jobId} ({removed} photo(s) removed from the library).",
          ["dryRun"] = false,
          ["plan"] = undone.DeepClone(),
        };
      }, token);

  private Task<JsonObject> ImportSpeedAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.imports.speed", arguments, async ct =>
      {
        var jobId = Required(arguments, "jobId");
        var speed = Required(arguments, "speed");
        if (IsDryRun(arguments))
        {
          _ = await JobStateAsync(jobId, ct, fieldName: "jobId").ConfigureAwait(false);
          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: job {jobId} speed would be set to {speed}.",
            ["dryRun"] = true,
            ["speed"] = speed,
            ["profile"] = speed,
          };
        }

        var updated = await PatchJsonAsync($"/api/app/imports/{Uri.EscapeDataString(jobId)}/speed", new JsonObject { ["speed"] = speed }, ct).ConfigureAwait(false);
        return new JsonObject
        {
          ["changeId"] = jobId,
          ["summary"] = $"Set speed of job {jobId} to {speed}.",
          ["dryRun"] = false,
          ["speed"] = updated["speed"]?.DeepClone() ?? speed,
          ["profile"] = updated["profile"]?.DeepClone() ?? speed,
        };
      }, token);

  private Task<JsonObject> FolderWatchAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.folders.watch", arguments, async ct =>
      {
        var action = Required(arguments, "action");
        var dryRun = IsDryRun(arguments);
        switch (action)
        {
          case "watch":
          {
            var sourceFolderId = Optional(arguments, "sourceFolderId") ?? throw new CapabilityProblem("sourceFolderId is required when action is watch.", field: "sourceFolderId");
            var every = arguments.ContainsKey("every") && arguments["every"] is null ? null : Optional(arguments, "every");
            if (every is not null && WatchEvery.Period(every) is null)
            {
              throw new CapabilityProblem("every must be live, hourly, daily, weekly, or null.", field: "every");
            }

            if (dryRun)
            {
              await RequireSourceFolderExistsAsync(sourceFolderId, ct).ConfigureAwait(false);
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = every is null ? $"Dry run: watching would be stopped for {sourceFolderId}." : $"Dry run: folder {sourceFolderId} would be watched {every}.",
                ["dryRun"] = true,
              };
            }

            await PostAsync("/api/app/folders/watch", new JsonObject { ["sourceFolderId"] = sourceFolderId, ["every"] = every }, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = sourceFolderId,
              ["summary"] = every is null ? $"Stopped watching folder {sourceFolderId}." : $"Watching folder {sourceFolderId} ({every}).",
              ["dryRun"] = false,
            };
          }
          case "leaveOut":
          case "keep":
          {
            var sourceFolderId = Optional(arguments, "sourceFolderId") ?? throw new CapabilityProblem($"sourceFolderId is required when action is {action}.", field: "sourceFolderId");
            var folderKey = Optional(arguments, "folderKey");
            if (dryRun)
            {
              _ = await GetAsync($"/api/app/folders/holding?sourceFolderId={Uri.EscapeDataString(sourceFolderId)}&folderKey={Uri.EscapeDataString(folderKey ?? string.Empty)}", ct).ConfigureAwait(false);
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: folder {sourceFolderId} ({folderKey ?? "/"}) would be {(action == "leaveOut" ? "excluded" : "kept")}.",
                ["dryRun"] = true,
              };
            }

            var route = action == "leaveOut" ? "/api/app/folders/leave-out" : "/api/app/folders/keep";
            var done = await PostAsync(route, new JsonObject { ["sourceFolderId"] = sourceFolderId, ["folderKey"] = folderKey }, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = sourceFolderId,
              ["summary"] = $"{(action == "leaveOut" ? "Excluded" : "Restored")} {done["photos"]?.GetValue<int>() ?? 0} photo(s) in {sourceFolderId}.",
              ["dryRun"] = false,
            };
          }
          case "keepPhotos":
          {
            var ids = RequiredStrings(arguments, "minnexItemIds");
            if (dryRun)
            {
              foreach (var itemId in ids)
              {
                try
                {
                  _ = await GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(itemId)}", ct).ConfigureAwait(false);
                }
                catch (CapabilityProblem problem)
                {
                  throw new CapabilityProblem(problem.Message, problem.Code, field: "minnexItemIds", hint: problem.Hint);
                }
              }

              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: {ids.Count} photo(s) would be kept in the library.",
                ["dryRun"] = true,
              };
            }

            var done = await PostAsync("/api/app/folders/keep-photos", new JsonObject { ["minnexItemIds"] = new JsonArray(ids.Select(i => (JsonNode)i).ToArray()) }, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = $"keep_photos_{ids.Count}",
              ["summary"] = $"Kept {done["photos"]?.GetValue<int>() ?? ids.Count} photo(s) in the library.",
              ["dryRun"] = false,
            };
          }
          case "answerReturned":
          {
            var answer = Optional(arguments, "answer") ?? throw new CapabilityProblem("answer ('keep' or 'leave') is required when action is answerReturned.", field: "answer");
            if (dryRun)
            {
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: returned photos would be answered '{answer}'.",
                ["dryRun"] = true,
              };
            }

            var done = await PostAsync("/api/app/folders/returned", new JsonObject { ["answer"] = answer }, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = $"returned_{answer}",
              ["summary"] = $"Answered '{answer}' for {done["photos"]?.GetValue<int>() ?? 0} returned photo(s).",
              ["dryRun"] = false,
            };
          }
          case "makeAlbums":
          {
            var sourceFolderId = Optional(arguments, "sourceFolderId") ?? throw new CapabilityProblem("sourceFolderId is required when action is makeAlbums.", field: "sourceFolderId");
            var folderKey = Optional(arguments, "folderKey");
            if (dryRun)
            {
              _ = await GetAsync($"/api/app/folders/holding?sourceFolderId={Uri.EscapeDataString(sourceFolderId)}&folderKey={Uri.EscapeDataString(folderKey ?? string.Empty)}", ct).ConfigureAwait(false);
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: smart albums would be created from folder {sourceFolderId}.",
                ["dryRun"] = true,
              };
            }

            var done = await PostAsync("/api/app/folders/album", new JsonObject { ["sourceFolderId"] = sourceFolderId, ["folderKey"] = folderKey }, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = done["group"]?.DeepClone(),
              ["summary"] = $"Created {done["albums"]?.GetValue<int>() ?? 0} smart album(s) from folder {sourceFolderId}.",
              ["dryRun"] = false,
            };
          }
          case "download":
          {
            var sourceFolderId = Optional(arguments, "sourceFolderId") ?? throw new CapabilityProblem("sourceFolderId is required when action is download.", field: "sourceFolderId");
            if (dryRun)
            {
              var plan = await GetAsync($"/api/app/folders/plan?sourceFolderId={Uri.EscapeDataString(sourceFolderId)}", ct).ConfigureAwait(false);
              return new JsonObject
              {
                ["changeId"] = null,
                ["summary"] = $"Dry run: {plan["files"]?.GetValue<int>() ?? 0} cloud file(s) would be downloaded for {sourceFolderId}.",
                ["dryRun"] = true,
              };
            }

            var started = await PostAsync("/api/app/folders/download", new JsonObject { ["sourceFolderId"] = sourceFolderId }, ct).ConfigureAwait(false);
            return new JsonObject
            {
              ["changeId"] = sourceFolderId,
              ["summary"] = $"Downloading {started["files"]?.GetValue<int>() ?? 0} cloud file(s) for {sourceFolderId}.",
              ["dryRun"] = false,
            };
          }
          default:
            throw new CapabilityProblem($"Unknown folder action '{action}'.", field: "action");
        }
      }, token);

  private async Task RequireSourceFolderExistsAsync(string sourceFolderId, CancellationToken token)
  {
    var raw = await GetAsync("/api/app/folders", token).ConfigureAwait(false);
    var folders = (raw as JsonArray ?? raw["folders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
    if (!folders.Any(f => string.Equals(f["id"]?.GetValue<string>() ?? f["sourceFolderId"]?.GetValue<string>(), sourceFolderId, StringComparison.Ordinal)))
    {
      throw new CapabilityProblem($"Source folder '{sourceFolderId}' was not found.", "not_found", field: "sourceFolderId");
    }
  }

  private Task<JsonObject> TracksImportAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.tracks.import", arguments, async ct =>
      {
        var paths = RequiredStrings(arguments, "paths", maxItems: 500);
        var timeZone = Optional(arguments, "timeZone");
        var name = Optional(arguments, "name");
        if (timeZone is not null && StoryTimeZones.Find(timeZone) is null)
        {
          throw new CapabilityProblem($"'{timeZone}' is not a valid time zone.", field: "timeZone");
        }

        if (IsDryRun(arguments))
        {
          var (tracks, locations) = TrackImports.FindAll(paths);
          if (tracks.Count == 0 && locations.Count == 0)
          {
            throw new CapabilityProblem("No workout, route, visit, or location history files were found in paths.", field: "paths");
          }

          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: found {tracks.Count} workout track file(s) and {locations.Count} location history file(s) ready to import.",
            ["dryRun"] = true,
            ["trackFiles"] = tracks.Count,
            ["locationFiles"] = locations.Count,
            ["locationJobId"] = null,
          };
        }

        var body = new JsonObject
        {
          ["paths"] = new JsonArray(paths.Select(p => (JsonNode)p).ToArray()),
        };
        if (timeZone is not null)
        {
          body["timeZone"] = timeZone;
        }

        if (name is not null)
        {
          body["name"] = name;
        }

        JsonNode started;
        try
        {
          started = await PostAsync("/api/app/tracks/import", body, ct).ConfigureAwait(false);
        }
        catch (CapabilityProblem problem) when (problem.Field is null)
        {
          throw new CapabilityProblem(problem.Message, problem.Code, field: "paths", hint: problem.Hint);
        }

        var jobId = started["jobId"]?.GetValue<string>();
        var trackCount = started["trackFiles"]?.GetValue<int>() ?? 0;
        var locCount = started["locationFiles"]?.GetValue<int>() ?? 0;
        return new JsonObject
        {
          ["changeId"] = jobId,
          ["summary"] = $"Importing {trackCount} track file(s) and {locCount} location file(s): job {jobId}.",
          ["dryRun"] = false,
          ["trackFiles"] = trackCount,
          ["locationFiles"] = locCount,
          ["locationJobId"] = started["locationJobId"]?.DeepClone(),
        };
      }, token);

  private Task<JsonObject> JobRerunAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.jobs.rerun", arguments, async ct =>
      {
        var jobId = Required(arguments, "jobId");
        var scope = Optional(arguments, "scope") ?? "failed";
        var stage = Optional(arguments, "stage");
        var name = Optional(arguments, "name");
        if (IsDryRun(arguments))
        {
          _ = await JobStateAsync(jobId, ct, fieldName: "jobId").ConfigureAwait(false);
          if (stage is not null)
          {
            var stagesResp = await GetAsync("/api/app/stages", ct).ConfigureAwait(false);
            var knownStages = (stagesResp["stages"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();
            if (!knownStages.Any(s => string.Equals(s["id"]?.GetValue<string>(), stage, StringComparison.Ordinal)))
            {
              throw new CapabilityProblem($"Unknown pipeline stage '{stage}'.", field: "stage");
            }
          }

          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: job {jobId} can be rerun (scope: {scope}{(stage is null ? string.Empty : $", stage: {stage}")}).",
            ["dryRun"] = true,
          };
        }

        var body = new JsonObject { ["scope"] = scope };
        if (stage is not null)
        {
          body["stage"] = stage;
        }

        if (name is not null)
        {
          body["name"] = name;
        }

        var created = await PostAsync($"/api/app/jobs/{Uri.EscapeDataString(jobId)}/rerun", body, ct).ConfigureAwait(false);
        var rerunJobId = created["job"]?["jobId"]?.GetValue<string>() ?? created["jobId"]?.GetValue<string>();
        return new JsonObject
        {
          ["changeId"] = rerunJobId,
          ["summary"] = $"Started rerun job {rerunJobId} from {jobId} (scope: {scope}).",
          ["dryRun"] = false,
        };
      }, token);

  private Task<JsonObject> PauseAllJobsAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.jobs.pause", arguments, async ct =>
      {
        if (IsDryRun(arguments))
        {
          var jobs = ((await GetAsync("/api/app/jobs?state=pending,running&limit=500", ct).ConfigureAwait(false))["jobs"] as JsonArray ?? new JsonArray())
              .OfType<JsonObject>()
              .Select(j => j["jobId"]?.GetValue<string>())
              .Where(id => !string.IsNullOrWhiteSpace(id))
              .ToArray();
          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: {jobs.Length} job(s) would be paused.",
            ["dryRun"] = true,
            ["count"] = jobs.Length,
            ["pausedJobIds"] = new JsonArray(jobs.Select(id => (JsonNode)id!).ToArray()),
          };
        }

        var response = await PostAsync("/api/app/jobs/pause-all", new JsonObject(), ct).ConfigureAwait(false);
        var paused = (response["pausedJobIds"] as JsonArray ?? new JsonArray()).DeepClone().AsArray();
        var count = response["count"]?.GetValue<int>() ?? paused.Count;
        return new JsonObject
        {
          ["changeId"] = null,
          ["summary"] = count == 0 ? "No active jobs were running." : $"Paused {count} job(s).",
          ["dryRun"] = false,
          ["count"] = count,
          ["pausedJobIds"] = paused,
        };
      }, token);

  private Task<JsonObject> ResumeAllJobsAsync(JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.jobs.resume", arguments, async ct =>
      {
        if (IsDryRun(arguments))
        {
          var jobs = ((await GetAsync("/api/app/jobs?state=paused&limit=500", ct).ConfigureAwait(false))["jobs"] as JsonArray ?? new JsonArray())
              .OfType<JsonObject>()
              .Select(j => j["jobId"]?.GetValue<string>())
              .Where(id => !string.IsNullOrWhiteSpace(id))
              .ToArray();
          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: {jobs.Length} job(s) would be resumed.",
            ["dryRun"] = true,
            ["count"] = jobs.Length,
            ["resumedJobIds"] = new JsonArray(jobs.Select(id => (JsonNode)id!).ToArray()),
          };
        }

        var response = await PostAsync("/api/app/jobs/resume-all", new JsonObject(), ct).ConfigureAwait(false);
        var resumed = (response["resumedJobIds"] as JsonArray ?? new JsonArray()).DeepClone().AsArray();
        var count = response["count"]?.GetValue<int>() ?? resumed.Count;
        return new JsonObject
        {
          ["changeId"] = null,
          ["summary"] = count == 0 ? "No paused jobs were waiting to resume." : $"Resumed {count} job(s).",
          ["dryRun"] = false,
          ["count"] = count,
          ["resumedJobIds"] = resumed,
        };
      }, token);

  private async Task<JsonObject> ControlJobAsync(JobControl control, JsonObject arguments, CancellationToken token)
  {
    if (control.Route == "pause" && OptionalBool(arguments, "all") == true)
    {
      return await PauseAllJobsAsync(arguments, token).ConfigureAwait(false);
    }

    if (control.Route == "resume" && OptionalBool(arguments, "all") == true)
    {
      return await ResumeAllJobsAsync(arguments, token).ConfigureAwait(false);
    }

    var jobId = Required(arguments, "id");
    if (IsDryRun(arguments))
    {
      var state = await JobStateAsync(jobId, token).ConfigureAwait(false);
      return control.ActsIn.Contains(state, StringComparer.Ordinal)
          ? new JsonObject { ["changeId"] = null, ["summary"] = $"Job {jobId} can be {control.Done}." }
          : throw control.Refused(jobId, state);
    }

    try
    {
      await PatchAsync($"/api/app/jobs/{Uri.EscapeDataString(jobId)}/{control.Route}", token).ConfigureAwait(false);
      return new JsonObject { ["changeId"] = jobId, ["summary"] = $"Job {jobId} {control.Words}" };
    }
    catch (CapabilityProblem problem) when (problem.Code == "conflict")
    {
      var state = await JobStateAsync(jobId, token).ConfigureAwait(false);
      return control.AlreadyIn.Contains(state, StringComparer.Ordinal)
          ? new JsonObject { ["changeId"] = jobId, ["summary"] = $"Job {jobId} {control.AlreadyWords}" }
          : throw control.Refused(jobId, state);
    }
  }

  private async Task<string> JobStateAsync(string jobId, CancellationToken token, string fieldName = "id")
  {
    JsonNode response;
    try
    {
      response = await GetAsync($"/api/app/jobs/{Uri.EscapeDataString(jobId)}", token).ConfigureAwait(false);
    }
    catch (CapabilityProblem problem) when (problem.Field is null)
    {
      throw new CapabilityProblem(problem.Message, problem.Code, field: fieldName, hint: problem.Hint);
    }

    return response["job"]?["state"]?.GetValue<string>()
        ?? throw new CapabilityProblem($"Job '{jobId}' was not found.", "not_found", field: fieldName);
  }

  private sealed record JobControl(string Route, string Title, string Description, string Done, string Words, string AlreadyWords, string[] ActsIn, string[] AlreadyIn)
  {
    public CapabilityProblem Refused(string jobId, string state) => new($"Job {jobId} is {state}: it cannot be {Done}.", "conflict");
  }
}
