using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// The pinned results of the copy-detection descriptor measurement (measured on Holidays and Copydays of the retrieval
/// corpus, testdata/manifests/retrieval.manifest.json, and on DISC21) and the AM8 text that states the choice. Each
/// check is also run on a changed copy, which it must refuse.
/// </summary>
internal static class CopyDescriptorResultTests
{
  /// <summary>The measured crop recall at precision 0.99 of the chosen model, tier and number type, rounded down to two decimals.</summary>
  public const double MinimumCropRecall = 0.83;

  private static readonly string[] ModelIds = { "copynce-vits-224", "sscd-disc-mixup" };

  public static void Run(string repoRoot)
  {
    var documents = ModelIds.Select(id => Load(CopyDescriptorResult.PinnedPath(repoRoot, id))).ToArray();
    var am8 = File.ReadAllText(Path.Combine(repoRoot, "docs", "M8-duplicate-detection.md"));
    Check(documents, am8);
    RefusesChangedCopies(documents, am8);
    RefusesMissingAndBrokenFiles();
    Console.WriteLine("Copy descriptor result tests passed.");
  }

  public static JsonObject Load(string path)
  {
    Require(File.Exists(path), $"The copy descriptor result {path} is missing.");
    try
    {
      return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidOperationException($"The copy descriptor result {path} is not a JSON object.");
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException($"The copy descriptor result {path} does not parse: {ex.Message}");
    }
  }

  public static void Check(IReadOnlyList<JsonObject> documents, string am8)
  {
    foreach (var document in documents)
    {
      Require(Value<int>(document, "schema_version") == CopyDescriptorResult.SchemaVersion, $"schema_version must be {CopyDescriptorResult.SchemaVersion}.");
      var id = Value<string>(document, "model", "id");
      foreach (var field in new[] { "code_license", "weights_license", "license_url" })
      {
        Require(document["model"]?[field] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Trim().Length > 0, $"{id}: model.{field} must be stated.");
      }

      foreach (var tier in CopyDescriptorResult.Tiers)
      {
        foreach (var type in CopyDescriptorResult.NumberTypes)
        {
          foreach (var (kind, truePairs) in CopyDescriptorResult.ChangeKinds.Append((CopyDescriptorResult.Strong, CopyDescriptorResult.StrongTruePairs)))
          {
            Require(document["copydays"]?["tiers"]?[tier]?[type]?["kinds"]?[kind] is JsonObject, $"{id}: Copydays {tier} {type} has no {kind}.");
            Require(Value<long>(document, "copydays", "tiers", tier, type, "kinds", kind, "true_pairs") == truePairs, $"{id}: Copydays {tier} {type} {kind} must have {truePairs} true pairs.");
          }
        }
      }

      Require(document["disc21"] is JsonObject disc21 && disc21.Count > 0 && OnlyNumbers(disc21), $"{id}: the disc21 block must be present and hold numbers only.");
    }

    var chosen = documents.Where(document => document["chosen"] is JsonValue value && value.GetValueKind() == JsonValueKind.True).ToArray();
    Require(chosen.Length == 1, $"Exactly one result must be chosen; {chosen.Length} are.");
    var result = chosen[0];
    var model = Value<string>(result, "model", "id");
    var tierChosen = Value<string>(result, "choice", "tier");
    var typeChosen = Value<string>(result, "choice", "number_type");
    var kinds = new[] { "copydays", "tiers", tierChosen, typeChosen, "kinds" };
    var crop = Value<double>(result, kinds.Append("crop").Append("recall_at_precision_099").ToArray());
    Require(crop >= MinimumCropRecall, Invariant($"{model}: the crop recall at precision 0.99 is {crop}, under {MinimumCropRecall}."));
    var dimension = Value<int>(result, "choice", "dimension");
    Require(dimension == Value<int>(result, "performance", "dimension"), $"{model}: choice.dimension must be performance.dimension.");
    var distance = Value<double>(result, "choice", "default_distance");
    Require(distance == Value<double>(result, kinds.Append("all").Append("distance_at_precision_099").ToArray()), $"{model}: choice.default_distance must be the distance at precision 0.99 of all.");

    var section = Section55(am8);
    var distanceText = result["choice"]!["default_distance"]!.ToJsonString();
    foreach (var stated in new[] { model, dimension.ToString(CultureInfo.InvariantCulture), typeChosen, tierChosen, distanceText })
    {
      Require(section.Contains(stated, StringComparison.Ordinal), $"AM8 Section 5.5 must state {stated}.");
    }
  }

  private static void RefusesChangedCopies(IReadOnlyList<JsonObject> documents, string am8)
  {
    var chosenIndex = documents.ToList().FindIndex(document => document["chosen"]!.GetValue<bool>());
    var tier = documents[chosenIndex]["choice"]!["tier"]!.GetValue<string>();
    var type = documents[chosenIndex]["choice"]!["number_type"]!.GetValue<string>();
    void Refuses(string change, Action<JsonObject[]> edit, Func<string, string>? editText = null)
    {
      var copies = documents.Select(document => (JsonObject)document.DeepClone()).ToArray();
      edit(copies);
      try
      {
        Check(copies, editText is null ? am8 : editText(am8));
      }
      catch (InvalidOperationException)
      {
        return;
      }

      throw new InvalidOperationException($"The check of the copy descriptor results must refuse {change}.");
    }

    JsonObject Kinds(JsonObject[] copies, int index, string atTier, string atType) => (JsonObject)copies[index]["copydays"]!["tiers"]![atTier]![atType]!["kinds"]!;
    Refuses("another schema_version", copies => copies[1]["schema_version"] = 2);
    Refuses("no chosen result", copies => copies[chosenIndex]["chosen"] = false);
    Refuses("two chosen results", copies => copies[1 - chosenIndex]["chosen"] = true);
    Refuses("a missing kind of change", copies => Kinds(copies, 1 - chosenIndex, CopyDescriptorResult.Large, CopyDescriptorResult.Int8).Remove("turn"));
    Refuses("a missing strong row", copies => Kinds(copies, 0, CopyDescriptorResult.Medium, CopyDescriptorResult.Float32).Remove(CopyDescriptorResult.Strong));
    Refuses("another true pair count", copies => Kinds(copies, 0, CopyDescriptorResult.Medium, CopyDescriptorResult.Float32)["thumbnail"]!["true_pairs"] = 156);
    Refuses("a crop recall under the minimum", copies => Kinds(copies, chosenIndex, tier, type)["crop"]!["recall_at_precision_099"] = MinimumCropRecall - 0.01);
    Refuses("a choice dimension other than the model's", copies => copies[chosenIndex]["choice"]!["dimension"] = copies[chosenIndex]["performance"]!["dimension"]!.GetValue<int>() + 1);
    Refuses("a default distance other than the distance of all", copies => copies[chosenIndex]["choice"]!["default_distance"] = copies[chosenIndex]["choice"]!["default_distance"]!.GetValue<double>() + 0.001);
    Refuses("a missing disc21 block", copies => copies[1 - chosenIndex].Remove("disc21"));
    Refuses("a disc21 value that is not a number", copies => copies[0]["disc21"]!["queries"] = "many");
    Refuses("an empty weights licence", copies => copies[1]["model"]!["weights_license"] = " ");
    Refuses("a missing licence URL", copies => ((JsonObject)copies[0]["model"]!).Remove("license_url"));
    Refuses("an empty code licence", copies => copies[0]["model"]!["code_license"] = string.Empty);
    var distanceText = documents[chosenIndex]["choice"]!["default_distance"]!.ToJsonString();
    Refuses("an AM8 Section 5.5 without the default distance", _ => { }, text => Section55Replaced(text, distanceText, "?"));
    Refuses("an AM8 Section 5.5 without the tier", _ => { }, text => Section55Replaced(text, tier, "?"));
    Refuses("an AM8 Section 5.5 without the model", _ => { }, text => Section55Replaced(text, documents[chosenIndex]["model"]!["id"]!.GetValue<string>(), "?"));
  }

  private static void RefusesMissingAndBrokenFiles()
  {
    var folder = Path.Combine(Path.GetTempPath(), "minnex-copy-descriptor-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var broken = Path.Combine(folder, "broken.json");
      File.WriteAllText(broken, "{ \"schema_version\": 1, ");
      foreach (var path in new[] { Path.Combine(folder, "missing.json"), broken })
      {
        try
        {
          Load(path);
        }
        catch (InvalidOperationException)
        {
          continue;
        }

        throw new InvalidOperationException($"Reading {Path.GetFileName(path)} must fail.");
      }
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  /// <summary>AM8 Section 5.5, from its heading to the next heading or rule.</summary>
  private static string Section55(string am8)
  {
    var start = am8.IndexOf("### 5.5", StringComparison.Ordinal);
    Require(start >= 0, "AM8 must have a Section 5.5.");
    var ends = new[] { "\n## ", "\n### ", "\n---" }.Select(marker => am8.IndexOf(marker, start + 7, StringComparison.Ordinal)).Where(index => index > 0);
    return am8[start..(ends.Any() ? ends.Min() : am8.Length)];
  }

  private static string Section55Replaced(string am8, string text, string replacement)
  {
    var section = Section55(am8);
    return am8.Replace(section, section.Replace(text, replacement, StringComparison.Ordinal), StringComparison.Ordinal);
  }

  private static bool OnlyNumbers(JsonNode node) => node switch
  {
    JsonObject obj => obj.All(entry => entry.Value is not null && OnlyNumbers(entry.Value)),
    JsonArray array => array.All(item => item is not null && OnlyNumbers(item)),
    JsonValue value => value.GetValueKind() == JsonValueKind.Number,
    _ => false,
  };

  private static T Value<T>(JsonNode document, params string[] path)
  {
    JsonNode? node = document;
    foreach (var key in path)
    {
      node = node is JsonObject obj && obj.TryGetPropertyValue(key, out var child) ? child : null;
      Require(node is not null, $"The copy descriptor result has no {string.Join('.', path)}.");
    }

    try
    {
      return node!.GetValue<T>();
    }
    catch (Exception ex) when (ex is InvalidOperationException or FormatException)
    {
      throw new InvalidOperationException($"{string.Join('.', path)} of the copy descriptor result is not a {typeof(T).Name}.");
    }
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
