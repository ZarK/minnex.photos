using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.User.Client;

namespace Minnex.Photos.Sidecar.Studio;

/// <summary>
/// The photo tools of Minnex Studio (minnex.core contracts/studio-photos.md) as Photos uses them: their names, the
/// parameters each takes with the limits and defaults of the contract, the one tool that always shows a preview first,
/// and the plain words for why a tool cannot be used. The words Photos says about Studio are here and nowhere else.
/// </summary>
internal static class StudioTools
{
  public const string Edit = "edit";
  public const string Expand = "expand";
  public const string Relight = "relight";
  public const string FaceRestore = "face-restore";
  public const string Animate = "animate";

  /// <summary>The tools in the order the app lists them.</summary>
  public static readonly IReadOnlyList<string> All = new[] { Edit, Expand, Relight, FaceRestore, Animate };

  public const string PreviewQuality = "preview";
  public const string FinalQuality = "final";

  /// <summary>The longest side of a picture sent to Studio, which is Studio's own limit.</summary>
  public const int MostEdge = 8192;

  /// <summary>The most bytes of a picture sent to Studio; Studio takes 128 MB, and a request of this size still finishes.</summary>
  public const long MostBytes = 96L * 1024 * 1024;

  /// <summary>The most bytes of one result Photos takes from Studio.</summary>
  public const long MostResultBytes = 512L * 1024 * 1024;

  /// <summary>The longest prompt; Studio takes 3800 characters.</summary>
  public const int MostPrompt = 3800;

  public static readonly string[] Directions = { "left", "right", "top", "bottom", "front", "back" };

  public static bool IsTool(string? tool) => tool is not null && All.Contains(tool, StringComparer.Ordinal);

  /// <summary>The name the app shows for a tool.</summary>
  public static string Title(string tool) => tool switch
  {
    Edit => "Edit with a prompt",
    Expand => "Expand",
    Relight => "Relight",
    FaceRestore => "Restore photo",
    Animate => "Animate",
    _ => tool,
  };

  /// <summary>Restore photo can change how a person looks, so its result is always seen as a preview before it is kept.</summary>
  public static bool RequiresPreview(string tool) => tool == FaceRestore;

  /// <summary>Animate makes a video; the other tools make a picture.</summary>
  public static bool MakesVideo(string tool) => tool == Animate;

  /// <summary>The parameters a tool takes, read strictly, with the contract's defaults filled in.</summary>
  /// <exception cref="IntentValidationException">A parameter is missing, unknown or out of its range.</exception>
  public static JsonObject ParseParams(string tool, JsonElement? element)
  {
    if (element is not { ValueKind: JsonValueKind.Object } parameters)
    {
      throw new IntentValidationException("params", "params is an object.");
    }

    switch (tool)
    {
      case Edit:
        Only(parameters, "prompt", "strength");
        return new JsonObject { ["prompt"] = Prompt(parameters, required: true), ["strength"] = Number(parameters, "strength", 0, 1, 0.6) };
      case Expand:
        Only(parameters, "margins", "prompt");
        var margins = Margins(parameters);
        return new JsonObject { ["margins"] = margins, ["prompt"] = Prompt(parameters, required: false) };
      case Relight:
        Only(parameters, "prompt", "direction");
        var light = new JsonObject { ["prompt"] = Prompt(parameters, required: true) };
        if (parameters.TryGetProperty("direction", out var direction) && direction.ValueKind != JsonValueKind.Null)
        {
          var name = direction.ValueKind == JsonValueKind.String ? direction.GetString() : null;
          light["direction"] = name is not null && Directions.Contains(name, StringComparer.Ordinal)
              ? name
              : throw new IntentValidationException("params.direction", $"direction is one of {string.Join(", ", Directions)}.");
        }

        return light;
      case FaceRestore:
        Only(parameters, "fidelity");
        return new JsonObject { ["fidelity"] = Number(parameters, "fidelity", 0, 1, 0.7) };
      case Animate:
        Only(parameters, "prompt", "seconds");
        return new JsonObject { ["prompt"] = Prompt(parameters, required: false), ["seconds"] = Number(parameters, "seconds", 2, 10, 5) };
      default:
        throw new IntentValidationException("tool", $"'{tool}' is not a Studio tool.");
    }
  }

  private static void Only(JsonElement parameters, params string[] names)
  {
    foreach (var property in parameters.EnumerateObject())
    {
      if (!names.Contains(property.Name, StringComparer.Ordinal))
      {
        throw new IntentValidationException($"params.{property.Name}", $"'{property.Name}' is not a setting of this tool.");
      }
    }
  }

  private static string Prompt(JsonElement parameters, bool required)
  {
    if (!parameters.TryGetProperty("prompt", out var value) || value.ValueKind == JsonValueKind.Null)
    {
      return required ? throw new IntentValidationException("params.prompt", "Write what Studio should do.") : string.Empty;
    }

    var text = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : throw new IntentValidationException("params.prompt", "prompt is text.");
    if (text.Length > MostPrompt)
    {
      throw new IntentValidationException("params.prompt", $"A prompt is at most {MostPrompt} characters.");
    }

    return text.Length == 0 && required ? throw new IntentValidationException("params.prompt", "Write what Studio should do.") : text;
  }

  private static double Number(JsonElement parameters, string name, double min, double max, double fallback)
  {
    if (!parameters.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
    {
      return fallback;
    }

    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || number < min || number > max)
    {
      throw new IntentValidationException($"params.{name}", $"{name} is a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
    }

    return Math.Round(number, 3);
  }

  private static JsonObject Margins(JsonElement parameters)
  {
    if (!parameters.TryGetProperty("margins", out var element) || element.ValueKind != JsonValueKind.Object)
    {
      throw new IntentValidationException("params.margins", "margins are the pixels to add at the left, top, right and bottom.");
    }

    var margins = new JsonObject();
    long total = 0;
    foreach (var property in element.EnumerateObject())
    {
      if (property.Name is not ("left" or "top" or "right" or "bottom"))
      {
        throw new IntentValidationException($"params.margins.{property.Name}", "A margin is left, top, right or bottom.");
      }
    }

    foreach (var side in new[] { "left", "top", "right", "bottom" })
    {
      var pixels = 0;
      if (element.TryGetProperty(side, out var value) && value.ValueKind != JsonValueKind.Null)
      {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out pixels) || pixels < 0 || pixels > MostEdge)
        {
          throw new IntentValidationException($"params.margins.{side}", $"The {side} margin is a whole number of pixels from 0 to {MostEdge}.");
        }
      }

      margins[side] = pixels;
      total += pixels;
    }

    return total > 0 ? margins : throw new IntentValidationException("params.margins", "Add at least one margin above 0.");
  }

  /// <summary>
  /// An expand of a picture of this size stays within the longest side Studio takes; a size that is not known is checked
  /// when the picture is made.
  /// </summary>
  /// <exception cref="IntentValidationException">The expanded picture is larger than <see cref="MostEdge"/> on a side.</exception>
  public static void CheckExpandFits(string tool, JsonObject parameters, int? width, int? height)
  {
    if (tool != Expand || parameters["margins"] is not JsonObject margins || width is null || height is null)
    {
      return;
    }

    var wide = width.Value + (long)margins["left"]!.GetValue<int>() + margins["right"]!.GetValue<int>();
    var tall = height.Value + (long)margins["top"]!.GetValue<int>() + margins["bottom"]!.GetValue<int>();
    if (wide > MostEdge || tall > MostEdge)
    {
      throw new IntentValidationException("params.margins", $"The expanded picture would be {wide} by {tall} pixels. Minnex Studio takes up to {MostEdge} pixels on a side.");
    }
  }

  // ---------- the words ----------
  /// <summary>Why a tool cannot be used, from the reason in Studio's status, in plain words.</summary>
  public static (string Message, string Hint) ReasonWords(string tool, string? reason, IReadOnlyList<string> missing)
  {
    var names = missing.Count == 0 ? string.Empty : $" ({string.Join(", ", missing.Take(4))}{(missing.Count > 4 ? ", and more" : string.Empty)})";
    return reason switch
    {
      "comfyui_not_configured" => ("Minnex Studio has no ComfyUI set up.", "Open Minnex Studio and connect ComfyUI there."),
      "comfyui_unreachable" => ("Minnex Studio cannot reach ComfyUI.", "Start ComfyUI, then check again."),
      "models_missing" => ($"This tool needs models that Minnex Studio does not have{names}.", "Install them in Minnex Studio, then check again."),
      "nodes_missing" => ($"This tool needs ComfyUI nodes that are not installed{names}.", "Install them in ComfyUI, then check again."),
      "gpu_too_small" => ("The graphics card is too small for this tool.", "Use another tool, or run Minnex Studio on a larger card."),
      _ => ("Minnex Studio says this tool is not ready.", "Open Minnex Studio to see why, then check again."),
    };
  }

  /// <summary>The words for Studio itself being out of reach.</summary>
  public static (string Message, string Hint) AbsentWords(StudioAbsence absence) => absence switch
  {
    StudioAbsence.NotInstalled => ("Minnex Studio is not installed.", "Install Minnex Studio to use its photo tools here."),
    StudioAbsence.NotRunning => ("Minnex Studio is not running.", "Start Minnex Studio and open its page, then check again."),
    StudioAbsence.Refused => ("Minnex Studio did not accept this request.", "Restart Minnex Studio, then check again."),
    StudioAbsence.Outside => ("The Studio record points to another computer and was not used.", "Restart Minnex Studio on this computer, then check again."),
    StudioAbsence.Unreadable => ("Minnex Studio gave an answer Photos cannot read.", "Update Minnex Studio or Photos, then check again."),
    _ => ("Minnex Studio does not answer.", "Open Minnex Studio and wait until its page loads, then check again."),
  };

  /// <summary>The state the app names for each reason Studio cannot be used.</summary>
  public static string AbsentState(StudioAbsence absence) => absence switch
  {
    StudioAbsence.NotInstalled => "not_installed",
    StudioAbsence.NotRunning => "not_running",
    StudioAbsence.Refused => "refused",
    StudioAbsence.Outside => "outside",
    StudioAbsence.Unreadable => "unavailable",
    _ => "unreachable",
  };

  /// <summary>
  /// A path of a computer in a sentence: a drive (<c>C:\</c>), a share (<c>\\</c>), a home (<c>~/</c>), or a slash with a
  /// segment and another slash.
  /// </summary>
  private static readonly Regex PathLike = new(@"([A-Za-z]:[\\/]|\\\\|~[\\/]|(^|[^A-Za-z0-9.:])/[^/\s]+/)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  /// <summary>A plain name of a model or a node, as people read it: letters, digits, spaces and a few marks.</summary>
  private static readonly Regex PlainNamePattern = new(@"^[\p{L}\p{N}][\p{L}\p{N} ._+()'-]{0,79}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  /// <summary>Studio's own words for a job it could not finish.</summary>
  public const string StudioFailure = "Minnex Studio could not make this picture.";

  /// <summary>
  /// The words for a job that went wrong in Photos, not in Studio: the engine's log says why, under the reference given
  /// (the job's id).
  /// </summary>
  public static string PhotosFailure(string reference) => $"Photos could not finish this. The engine log says why (reference {reference}).";

  /// <summary>The words for a job Studio does not answer about while it waits.</summary>
  public const string WaitingForStudio = "Waiting for Minnex Studio to answer";

  /// <summary>
  /// Whether Studio's refusal may pass if asked again: it is busy (429), or it failed for a moment (500, 502, 503, 504).
  /// A tool that is not ready is not a moment's failure.
  /// </summary>
  public static bool IsTransient(HubApiException ex) => ex.Status is 429 or 500 or 502 or 503 or 504 && ex.Code != "tool_unavailable";

  /// <summary>
  /// What Studio says to a person in its list of what is missing, when it is a sentence rather than a name (for example
  /// that a model on the worker has to be reviewed first): kept when it holds no path and is short enough to read.
  /// </summary>
  public static IReadOnlyList<string> PeopleSentences(IEnumerable<string> entries) => entries
      .Select(entry => entry.Trim())
      .Where(text => text.Length is >= 12 and <= 200 && text.Contains(' ', StringComparison.Ordinal) && !PlainNamePattern.IsMatch(text)
          && !PathLike.IsMatch(text) && !text.Any(char.IsControl))
      .ToArray();

  /// <summary>The names of models or nodes Studio says are missing that are plain names; a name that holds a path is left out.</summary>
  public static IReadOnlyList<string> PlainNames(IEnumerable<string> names)
  {
    var plain = new List<string>();
    foreach (var name in names)
    {
      var text = name.Trim();
      if (PlainNamePattern.IsMatch(text) && !PathLike.IsMatch(text))
      {
        plain.Add(text);
      }
      else
      {
        Console.Error.WriteLine($"Minnex Studio named a missing model or node that is not a plain name: {name}");
      }
    }

    return plain;
  }

  /// <summary>
  /// What a failed call or job says to the person: Studio's own sentence when it is one for people (a call it refused),
  /// else a general one. A sentence that holds a path is never passed on.
  /// </summary>
  public static string Plain(HubApiException ex)
  {
    if (ex.Status >= 500 || ex.Code == "internal")
    {
      Console.Error.WriteLine($"Minnex Studio answered {ex.Status} {ex.Code}: {ex.Message}");
      return StudioFailure;
    }

    return PlainText(ex.Message) ?? StudioFailure;
  }

  /// <summary>A sentence from Studio for people, or null when it holds a path or is empty.</summary>
  public static string? PlainText(string? message)
  {
    if (string.IsNullOrWhiteSpace(message))
    {
      return null;
    }

    if (PathLike.IsMatch(message))
    {
      Console.Error.WriteLine($"Minnex Studio said: {message}");
      return null;
    }

    var text = message.Trim();
    return text.Length > 300 ? text[..300] + "..." : text;
  }

  /// <summary>Why Studio held a result back, in plain words.</summary>
  public static string WithheldWords(string? reason) => reason switch
  {
    "sensitivity_check" => "Minnex Studio held the result back: its own check stopped it.",
    "checker_missing" => "Minnex Studio held the result back: its check could not run.",
    _ => "Minnex Studio held the result back.",
  };

  /// <summary>The words of the notice on a generated picture: Photos has not looked at it.</summary>
  public const string NotCheckedLabel = "Generated by Studio — not checked";
}
