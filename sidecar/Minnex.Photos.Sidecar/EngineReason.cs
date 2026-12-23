using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Why the engine does a piece of background work, in ids and codes only: the app words it and resolves the names,
/// and honours the hidden people, so a reason never tells a name or a change's label (which can name a hidden person).
/// <list type="bullet">
/// <item><c>import</c>: an import asked for it (<see cref="ImportJobId"/>); <see cref="Topic"/> is the derivation.</item>
/// <item><c>change</c>: the owner's own change (<see cref="ChangeSetIds"/>, or the import they undid); <see cref="Topic"/>
/// is the change's command, or the derivation that follows it. A change of settings names the setting
/// (<see cref="Setting"/>), and whether it is on now when it is on or off.</item>
/// <item><c>rules</c>: this version works something out by newer rules (<see cref="RulesName"/>, <see cref="RulesVersion"/>);
/// <see cref="Topic"/> is the derivation.</item>
/// <item><c>library</c>: the library's own upkeep, such as copies found, new offline maps or the weather service
/// answering again; <see cref="Topic"/> is the derivation, or what changed in the library (<see cref="CopiesTopic"/>,
/// <see cref="NamesInFilesTopic"/>, <see cref="MapDataTopic"/>, <see cref="GonePhotosTopic"/>).</item>
/// </list>
/// </summary>
internal sealed record EngineReason
{
  public const string ImportKind = "import";
  public const string ChangeKind = "change";
  public const string RulesKind = "rules";
  public const string LibraryKind = "library";

  /// <summary>The topic of the engine's own changes about copies: photos found in several files, merged or split.</summary>
  public const string CopiesTopic = "copies";

  /// <summary>The topic of the people the engine made for names written in files.</summary>
  public const string NamesInFilesTopic = "names_in_files";

  /// <summary>The topic of places named again because the offline maps or place registers they are named from changed.</summary>
  public const string MapDataTopic = "map_data";

  /// <summary>
  /// The topic of photos placed again because the photo they were placed from is no longer in the library, found once
  /// when the library is cleaned of the rows of photos that are gone (<see cref="GoneMinnexItemRows.Clean"/>).
  /// </summary>
  public const string GonePhotosTopic = "gone_photos";

  public required string Kind { get; init; }

  public required string Topic { get; init; }

  /// <summary>The import the work follows.</summary>
  public string? ImportJobId { get; init; }

  /// <summary>The import the owner undid.</summary>
  public string? UndoneImportJobId { get; init; }

  /// <summary>Who made the change sets: user, engine or migration.</summary>
  public string? Origin { get; init; }

  public IReadOnlyList<string> ChangeSetIds { get; init; } = Array.Empty<string>();

  public IReadOnlyList<string> PersonIds { get; init; } = Array.Empty<string>();

  /// <summary>The family of rules that changed, such as <c>story_rules</c>.</summary>
  public string? RulesName { get; init; }

  public int? RulesVersion { get; init; }

  /// <summary>The library setting a change of settings set, by its key, such as <c>weather.enabled</c> (<see cref="IntentSettings"/>).</summary>
  public string? Setting { get; init; }

  /// <summary>Whether that setting is on now, for a setting that is on or off.</summary>
  public bool? SettingOn { get; init; }

  /// <summary>The photos the work is for, once it is a job.</summary>
  public int? Items { get; init; }

  /// <summary>The workouts that changed.</summary>
  public int? Workouts { get; init; }

  /// <summary>What makes two reasons one: everything but the ids they gather and the counts.</summary>
  public string Key => string.Join('|', Kind, Topic, ImportJobId, UndoneImportJobId, Origin, RulesName, RulesVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture), Setting, SettingOn?.ToString());

  public static EngineReason ForImport(string importJobId, string derivation, int? workouts = null) =>
      new() { Kind = ImportKind, Topic = derivation, ImportJobId = importJobId, Workouts = workouts };

  public static EngineReason ForRules(string derivation, string rules, int version) =>
      new() { Kind = RulesKind, Topic = derivation, RulesName = rules, RulesVersion = version };

  public static EngineReason ForLibrary(string derivation) => new() { Kind = LibraryKind, Topic = derivation };

  /// <summary>The owner undid an import (or its workouts and location histories), and the derivation tidies up after it.</summary>
  public static EngineReason ForUndo(string undoneImportJobId, string derivation) =>
      new() { Kind = ChangeKind, Topic = derivation, UndoneImportJobId = undoneImportJobId, Origin = IntentActor.User };

  /// <summary>
  /// The reason of change sets of one command: the owner's change, or the library's own when the engine or an import
  /// of earlier decisions made them. A change of settings names the setting, and whether it is on now.
  /// </summary>
  public static EngineReason ForChanges(string command, string origin, IEnumerable<string> changeSetIds, IEnumerable<string> personIds, int? items, string? setting = null, bool? settingOn = null) =>
      origin == IntentActor.User
          ? new() { Kind = ChangeKind, Topic = command, Origin = origin, ChangeSetIds = Distinct(changeSetIds), PersonIds = Distinct(personIds), Items = items, Setting = setting, SettingOn = settingOn }
          : new()
          {
            Kind = LibraryKind,
            Topic = command switch
            {
              "minnexItems.merge" or "minnexItems.split" or "faces.fold" => CopiesTopic,
              "people.create" => NamesInFilesTopic,
              _ => command,
            },
            Origin = origin,
            ChangeSetIds = Distinct(changeSetIds),
            PersonIds = Distinct(personIds),
            Items = items,
            Setting = setting,
            SettingOn = settingOn,
          };

  /// <summary>
  /// The reason a stage of a job asks for a derivation: the reason the job runs for, with the derivation as its
  /// topic; the import itself for a job of an import; the library's upkeep for any other job. A job that runs for
  /// several reasons (the owner's changes and copies the engine found, gathered into one job) gives the owner's change
  /// when it has one, else its first reason, with the ids of the reasons that are the same once their topic is the
  /// derivation, never those of another kind or origin. One read of the job's row on the caller's command and
  /// transaction, so a stage commit reads it inside its own write.
  /// </summary>
  public static EngineReason OfJob(SqliteCommand command, string jobId, string derivation, int? workouts = null)
  {
    ArgumentNullException.ThrowIfNull(command);
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    using var read = connection.CreateCommand();
    read.Transaction = command.Transaction;
    read.CommandText = "SELECT type, json_extract(job_params, '$.work.reasons'), json_extract(job_params, '$.importJobId') FROM jobs WHERE id = $id;";
    read.Parameters.AddWithValue("$id", jobId);
    using var reader = read.ExecuteReader();
    if (!reader.Read())
    {
      return ForLibrary(derivation) with { Workouts = workouts };
    }

    if (!reader.IsDBNull(1)
        && JsonNode.Parse(reader.GetString(1)) is JsonArray list
        && list.OfType<JsonObject>().Select(json => FromJson(json) with { Topic = derivation, Items = null, Workouts = workouts }).ToArray() is { Length: > 0 } reasons)
    {
      var chosen = reasons.FirstOrDefault(reason => reason is { Kind: ChangeKind, Origin: IntentActor.User }) ?? reasons[0];
      var same = reasons.Where(reason => reason.Key == chosen.Key).ToArray();
      return chosen with { ChangeSetIds = Distinct(same.SelectMany(reason => reason.ChangeSetIds)), PersonIds = Distinct(same.SelectMany(reason => reason.PersonIds)) };
    }

    if (!reader.IsDBNull(2))
    {
      return ForImport(reader.GetString(2), derivation, workouts);
    }

    return reader.GetString(0) == "import" ? ForImport(jobId, derivation, workouts) : ForLibrary(derivation) with { Workouts = workouts };
  }

  /// <summary>One reason of the same <see cref="Key"/> from both: the ids of both and the counts added up.</summary>
  public EngineReason Merge(EngineReason other)
  {
    ArgumentNullException.ThrowIfNull(other);
    return this with
    {
      ChangeSetIds = Distinct(ChangeSetIds.Concat(other.ChangeSetIds)),
      PersonIds = Distinct(PersonIds.Concat(other.PersonIds)),
      Items = Items is null && other.Items is null ? null : (Items ?? 0) + (other.Items ?? 0),
      Workouts = Workouts is null && other.Workouts is null ? null : (Workouts ?? 0) + (other.Workouts ?? 0),
    };
  }

  /// <summary>
  /// <c>{ kind, topic, refs: { importJobId?, undoneImportJobId?, changeSetIds?, personIds?, origin? }, rules?: { name,
  /// version }, setting?: { key, on? }, counts: { items?, workouts?, people?, changes? } }</c>; what is not known is left
  /// out.
  /// </summary>
  /// <param name="listedIds">The most change set ids and person ids listed; the counts tell how many there are.</param>
  public JsonObject ToJson(int listedIds = int.MaxValue)
  {
    var refs = new JsonObject();
    AddText(refs, "importJobId", ImportJobId);
    AddText(refs, "undoneImportJobId", UndoneImportJobId);
    if (ChangeSetIds.Count > 0)
    {
      refs["changeSetIds"] = new JsonArray(ChangeSetIds.Take(listedIds).Select(id => (JsonNode?)id).ToArray());
    }

    if (PersonIds.Count > 0)
    {
      refs["personIds"] = new JsonArray(PersonIds.Take(listedIds).Select(id => (JsonNode?)id).ToArray());
    }

    AddText(refs, "origin", Origin);
    var counts = new JsonObject();
    AddCount(counts, "items", Items);
    AddCount(counts, "workouts", Workouts);
    AddCount(counts, "people", PersonIds.Count > 0 ? PersonIds.Count : null);
    AddCount(counts, "changes", ChangeSetIds.Count > 0 ? ChangeSetIds.Count : null);
    var json = new JsonObject { ["kind"] = Kind, ["topic"] = Topic, ["refs"] = refs };
    if (RulesName is not null)
    {
      json["rules"] = new JsonObject { ["name"] = RulesName, ["version"] = RulesVersion };
    }

    if (Setting is not null)
    {
      var setting = new JsonObject { ["key"] = Setting };
      if (SettingOn is { } on)
      {
        setting["on"] = on;
      }

      json["setting"] = setting;
    }

    json["counts"] = counts;
    return json;
  }

  public static EngineReason FromJson(JsonObject json)
  {
    ArgumentNullException.ThrowIfNull(json);
    var refs = json["refs"] as JsonObject;
    var rules = json["rules"] as JsonObject;
    var setting = json["setting"] as JsonObject;
    var counts = json["counts"] as JsonObject;
    return new EngineReason
    {
      Kind = json["kind"]!.GetValue<string>(),
      Topic = json["topic"]!.GetValue<string>(),
      ImportJobId = refs?["importJobId"]?.GetValue<string>(),
      UndoneImportJobId = refs?["undoneImportJobId"]?.GetValue<string>(),
      Origin = refs?["origin"]?.GetValue<string>(),
      ChangeSetIds = Strings(refs?["changeSetIds"]),
      PersonIds = Strings(refs?["personIds"]),
      RulesName = rules?["name"]?.GetValue<string>(),
      RulesVersion = rules?["version"]?.GetValue<int>(),
      Setting = setting?["key"]?.GetValue<string>(),
      SettingOn = setting?["on"]?.GetValue<bool>(),
      Items = counts?["items"]?.GetValue<int>(),
      Workouts = counts?["workouts"]?.GetValue<int>(),
    };
  }

  private static void AddText(JsonObject json, string name, string? value)
  {
    if (value is not null)
    {
      json[name] = value;
    }
  }

  private static void AddCount(JsonObject json, string name, int? value)
  {
    if (value is not null)
    {
      json[name] = value;
    }
  }

  private static IReadOnlyList<string> Strings(JsonNode? node) =>
      node is JsonArray array ? array.Select(item => item!.GetValue<string>()).ToArray() : Array.Empty<string>();

  private static IReadOnlyList<string> Distinct(IEnumerable<string> ids) => ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
