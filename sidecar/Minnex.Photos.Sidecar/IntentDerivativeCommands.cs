using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.Studio;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The edited versions of a photo (<see cref="DerivativeStore"/>): <c>derivatives.create</c> keeps a version of a photo
/// made by a recipe of crop, rotate and exposure, <c>derivatives.keepStudio</c> keeps a result of Minnex Studio as a generated
/// version (<see cref="Studio.StudioJobs"/> asks for it when a job ends), <c>derivatives.delete</c> removes one. The picture is rendered from the
/// original before the command takes its write turn (<see cref="PrepareCreate"/>), so a render never holds up the library
/// (a result of Studio is a file already, held by its job: <see cref="PrepareKeepStudio"/>); the command records the row. A removed version is a state, so an undo gives it back with its file, which stays for a day
/// and is made again from its recipe when it is gone (a result of Studio has no such recipe: its file is the only copy). The original never changes and keeps all its own intent.
/// </summary>
internal static class IntentDerivativeCommands
{
  /// <summary>
  /// Renders the recipe on the original of the minnex item the command targets and gives the command the facts of the
  /// file, in place of anything the request carried: only the recipe, the version it replaces and the version it was
  /// edited from are the request's. An edit of a version is drawn on that version's frame (<see cref="EditFrame"/>), and
  /// the frame of the new one is kept with it.
  /// </summary>
  public static IntentPrepared PrepareCreate(IntentCommandRequest request, IntentServices services)
  {
    var payload = new IntentPayload(request.Payload);
    payload.AllowOnly("recipe", "replaces", "from");
    if (request.Targets.Count != 1)
    {
      throw new IntentValidationException("targets", "This command takes 1 target: a minnex item.");
    }

    var renderer = services.Renderer ?? throw new IntentValidationException("command", "This engine does not make edited versions.");
    var recipe = EditRecipe.Parse(payload.OptionalElement("recipe") ?? throw new IntentValidationException(payload.Field("recipe"), "recipe is required."), payload.Field("recipe"));
    var replaces = payload.OptionalString("replaces", 200);
    var from = payload.OptionalString("from", 200);
    if (request.DryRun)
    {
      var dryBody = new JsonObject
      {
        ["recipe"] = recipe.ToJson(),
        ["replaces"] = replaces,
        ["from"] = from,
        ["derivativeId"] = $"derivative_dryrun_{Guid.NewGuid():N}",
        ["minnexItemId"] = request.Targets[0],
        ["source"] = new JsonObject(),
        ["file"] = "dryrun.jpg",
        ["width"] = 1,
        ["height"] = 1,
        ["format"] = "jpeg",
        ["bytes"] = 1,
        ["sha256"] = new string('0', 64),
      };
      return new IntentPrepared(request with { Payload = JsonSerializer.SerializeToElement(dryBody) });
    }

    RenderedDerivative rendered;
    try
    {
      rendered = renderer.Render(request.Targets[0], recipe, from ?? replaces);
    }
    catch (DerivativeException ex) when (ex.Code is DerivativeStore.VersionNotFound or DerivativeStore.GeneratedVersion)
    {
      throw new IntentValidationException(payload.Field(from is null ? "replaces" : "from"), ex.Message);
    }
    catch (DerivativeException ex)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), ex.Message);
    }

    var body = new JsonObject
    {
      ["recipe"] = recipe.ToJson(),
      ["replaces"] = replaces,
      ["derivativeId"] = rendered.Id,
      ["minnexItemId"] = rendered.MinnexItemId,
      ["source"] = rendered.Frame.ToJson(),
      ["file"] = rendered.File,
      ["width"] = rendered.Width,
      ["height"] = rendered.Height,
      ["format"] = rendered.Format,
      ["bytes"] = rendered.Bytes,
      ["sha256"] = rendered.Sha256,
    };
    return new IntentPrepared(request with { Payload = JsonSerializer.SerializeToElement(body) }, () => renderer.Discard(rendered));
  }

  /// <summary><c>derivatives.create</c> {recipe, replaces?, from?}: a version of the minnex item; the version it replaces is removed in the same change.</summary>
  public static void Create(IntentCommandContext c)
  {
    c.Payload.AllowOnly("recipe", "replaces", "from", "derivativeId", "minnexItemId", "source", "file", "width", "height", "format", "bytes", "sha256");
    var item = c.SingleMinnexItemTarget();
    if (c.Payload.RequiredString("minnexItemId") != item.Id)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "The photo changed while the version was made.");
    }

    if (c.Payload.OptionalString("from", 200) is { } fromId)
    {
      var fromEntity = c.Entity(IntentTargetKind.Derivative, fromId, c.Payload.Field("from"));
      if (c.EntityField(IntentTargetKind.Derivative, fromEntity, "item")?.GetValue<string>() != item.Id)
      {
        throw new IntentValidationException(c.Payload.Field("from"), "That version is of another photo.");
      }
    }

    var id = c.Payload.RequiredString("derivativeId", 200);
    var replaces = c.Payload.OptionalString("replaces", 200);
    if (replaces is not null)
    {
      var old = c.Entity(IntentTargetKind.Derivative, replaces, c.Payload.Field("replaces"));
      if (c.EntityField(IntentTargetKind.Derivative, old, "item")?.GetValue<string>() != item.Id)
      {
        throw new IntentValidationException(c.Payload.Field("replaces"), "That version is of another photo.");
      }

      // What Studio made is never removed by an edit of Photos that takes its place.
      if (c.EntityField(IntentTargetKind.Derivative, old, "kind")?.GetValue<string>() == DerivativeStore.StudioKind)
      {
        throw new IntentValidationException(c.Payload.Field("replaces"), DerivativeStore.GeneratedNotEdited);
      }

      SetDerivative(c, old, "state", "deleted", item.Id);
    }

    WriteVersion(
        c,
        id,
        item.Id,
        DerivativeStore.EditKind,
        JsonNode.Parse(c.Payload.OptionalElement("recipe")!.Value.GetRawText()),
        JsonNode.Parse(c.Payload.OptionalElement("source")?.GetRawText() ?? throw new IntentValidationException(c.Payload.Field("source"), "source is required.")),
        generated: false);
    if (!c.Request.DryRun)
    {
      c.Write.AddCreated("derivativeId", id);
    }

    c.Label = replaces is null ? "Edited version saved" : "Edited version replaced";
  }

  /// <summary>
  /// Prepares <c>derivatives.keepStudio</c>: the facts of the result come from the job that holds it, in place of anything
  /// the request carried. A result is kept only while its job is saving it and no version names its file.
  /// </summary>
  public static IntentPrepared PrepareKeepStudio(IntentCommandRequest request, IntentServices services)
  {
    var payload = new IntentPayload(request.Payload);
    payload.AllowOnly("job");
    if (request.Targets.Count != 1)
    {
      throw new IntentValidationException("targets", "This command takes 1 target: a minnex item.");
    }

    var jobId = payload.RequiredString("job", 200);
    var results = services.Studio ?? throw new IntentValidationException("command", "This engine does not keep results of Minnex Studio.");
    var job = results.Saving(jobId, request.Targets[0]);
    var body = new JsonObject
    {
      ["job"] = job.Id,
      ["recipe"] = job.Recipe?.DeepClone() ?? throw new IntentValidationException(payload.Field("job"), "The result has no recipe."),
      ["derivativeId"] = job.ResultId,
      ["minnexItemId"] = job.MinnexItemId,
      ["file"] = job.ResultFile,
      ["width"] = job.ResultWidth,
      ["height"] = job.ResultHeight,
      ["format"] = job.ResultFormat,
      ["bytes"] = job.ResultBytes,
      ["sha256"] = job.ResultSha256,
    };
    return new IntentPrepared(request with { Payload = JsonSerializer.SerializeToElement(body) });
  }

  /// <summary>
  /// <c>derivatives.keepStudio</c> {job}: the result of a Studio job is a version of the minnex item. It is generated and not
  /// checked: Photos has not looked at it, so it follows the privacy of its photo and is no photo of the library.
  /// </summary>
  public static void KeepStudio(IntentCommandContext c)
  {
    c.Payload.AllowOnly("job", "recipe", "derivativeId", "minnexItemId", "file", "width", "height", "format", "bytes", "sha256");
    var item = c.SingleMinnexItemTarget();
    var minnexItemId = c.Payload.RequiredString("minnexItemId");
    if (minnexItemId != item.Id)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "The photo changed while the result was kept.");
    }

    var recipe = JsonNode.Parse(c.Payload.OptionalElement("recipe")!.Value.GetRawText());
    var id = c.Payload.RequiredString("derivativeId", 200);
    WriteVersion(c, id, item.Id, DerivativeStore.StudioKind, recipe, recipe!["source"]!.DeepClone(), generated: true);
    if (!c.Request.DryRun)
    {
      c.Write.AddCreated("derivativeId", id);
    }

    c.Label = "Studio version saved";
  }

  /// <summary>The fields of a new version, in the order they are recorded; the state is last, as the change the photo's history shows.</summary>
  private static void WriteVersion(IntentCommandContext c, string id, string itemId, string kind, JsonNode? recipe, JsonNode? source, bool generated)
  {
    SetDerivative(c, id, "item", itemId);
    SetDerivative(c, id, "kind", kind);
    SetDerivative(c, id, "recipe", recipe);
    SetDerivative(c, id, "source", source);
    SetDerivative(c, id, "generated", generated);
    SetDerivative(c, id, "file", c.Payload.RequiredString("file"));
    SetDerivative(c, id, "width", c.Payload.RequiredInteger("width", 1, int.MaxValue));
    SetDerivative(c, id, "height", c.Payload.RequiredInteger("height", 1, int.MaxValue));
    SetDerivative(c, id, "format", c.Payload.RequiredString("format"));
    SetDerivative(c, id, "bytes", c.Payload.RequiredInteger("bytes", 1, long.MaxValue));
    SetDerivative(c, id, "sha256", c.Payload.RequiredString("sha256"));
    SetDerivative(c, id, "state", "active", itemId);
  }

  /// <summary><c>derivatives.delete</c>: the edited version is removed; its photo and every other version stay.</summary>
  public static void Delete(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "an edited version");
    var id = c.Entity(IntentTargetKind.Derivative, c.Targets[0], IntentCommandContext.TargetField(0));
    SetDerivative(c, id, "state", "deleted", c.EntityField(IntentTargetKind.Derivative, id, "item")?.GetValue<string>());
    c.Label = "Edited version removed";
  }

  /// <summary>The versions of a retired minnex item go to the one it merged into.</summary>
  public static void CarryToSurvivor(IntentWriteContext write, string retiredId, string survivorId)
  {
    var command = write.Command($"SELECT id FROM {DerivativeStore.Table} WHERE minnex_item_id = $id AND state IS NOT NULL ORDER BY id;");
    command.Parameters.AddWithValue("$id", retiredId);
    var ids = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    foreach (var id in ids)
    {
      write.Set(IntentKey.Of(IntentTargetKind.Derivative, id, "item"), JsonValue.Create(survivorId), minnexItemId: survivorId, actor: IntentActor.Engine);
    }
  }

  private static void SetDerivative(IntentCommandContext c, string id, string field, JsonNode? value, string? minnexItemId = null) =>
      c.Write.Set(IntentKey.Of(IntentTargetKind.Derivative, id, field), value, minnexItemId: minnexItemId);

  private static void SetDerivative(IntentCommandContext c, string id, string field, string value, string? minnexItemId = null) =>
      SetDerivative(c, id, field, JsonValue.Create(value), minnexItemId);

  private static void SetDerivative(IntentCommandContext c, string id, string field, long value) =>
      SetDerivative(c, id, field, JsonValue.Create(value));

  private static void SetDerivative(IntentCommandContext c, string id, string field, bool value) =>
      SetDerivative(c, id, field, JsonValue.Create(value));
}
