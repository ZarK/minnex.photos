using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.User.Client;

namespace Minnex.Photos.Sidecar.Studio;

/// <summary>One tool as the app shows it: ready, or why it is not and what to do.</summary>
internal sealed record StudioToolState(string Tool, bool Ready, string? Reason, string? Message, string? Hint, IReadOnlyList<string> Missing)
{
  public JsonObject ToJson() => new()
  {
    ["tool"] = Tool,
    ["title"] = StudioTools.Title(Tool),
    ["ready"] = Ready,
    ["reason"] = Reason,
    ["message"] = Message,
    ["hint"] = Hint,
    ["missing"] = new JsonArray(Missing.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
    ["makesVideo"] = StudioTools.MakesVideo(Tool),
    ["previewFirst"] = StudioTools.RequiresPreview(Tool),
  };
}

/// <summary>
/// What the app knows of Minnex Studio: whether it is connected (<c>connected</c>: it runs and answers), and each tool's
/// state. <see cref="Message"/> and <see cref="Hint"/> say why Studio as a whole cannot be used and what to do.
/// </summary>
internal sealed record StudioState(bool Connected, string State, string? Version, string? Message, string? Hint, IReadOnlyList<StudioToolState> Tools)
{
  public const string Ready = "ready";
  public const string NoToolReady = "no_tool_ready";

  public bool IsReady(string tool) => Tools.Any(entry => entry.Tool == tool && entry.Ready);

  public StudioToolState? Tool(string tool) => Tools.FirstOrDefault(entry => entry.Tool == tool);

  public JsonObject ToJson() => new()
  {
    ["connected"] = Connected,
    ["state"] = State,
    ["version"] = Version,
    ["message"] = Message,
    ["hint"] = Hint,
    ["tools"] = new JsonArray(Tools.Select(entry => (JsonNode?)entry.ToJson()).ToArray()),
  };

  /// <summary>Studio is out of reach: every tool is listed, none is ready, each with the same reason.</summary>
  public static StudioState Absent(StudioAbsence absence, string state)
  {
    var (message, hint) = StudioTools.AbsentWords(absence);
    return new StudioState(false, state, null, message, hint, StudioTools.All.Select(tool => new StudioToolState(tool, false, state, message, hint, Array.Empty<string>())).ToArray());
  }

  /// <summary>Studio's own answer, every tool of the contract listed once, in the app's order.</summary>
  /// <exception cref="FormatException">The answer is not the status of the contract: Photos cannot read it.</exception>
  public static StudioState Of(JsonObject answer)
  {
    if (answer["tools"] is not JsonArray all || all.Any(item => item is not JsonObject entry || Text(entry["tool"]) is null || entry["ready"] is not JsonValue ready || ready.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
    {
      throw new FormatException("The status of Minnex Studio does not list its tools as the contract does.");
    }

    var listed = all.OfType<JsonObject>().ToList();
    var tools = new List<StudioToolState>();
    foreach (var tool in StudioTools.All)
    {
      var entry = listed.FirstOrDefault(item => Text(item["tool"]) == tool);
      if (entry is not null && entry["ready"]!.GetValue<bool>())
      {
        tools.Add(new StudioToolState(tool, true, null, null, null, Array.Empty<string>()));
        continue;
      }

      var reason = Text(entry?["reason"]);
      var missingText = (entry?["missing"] as JsonArray)?.Select(Text).OfType<string>().ToArray() ?? Array.Empty<string>();
      var missing = StudioTools.PlainNames(missingText);
      var (message, hint) = entry is null
          ? ("This version of Minnex Studio does not have this tool.", "Update Minnex Studio, then check again.")
          : StudioTools.ReasonWords(tool, reason, missing);
      // Studio's own sentence for a person (a model that waits for its review, say) is a better hint than the general one.
      if (StudioTools.PeopleSentences(missingText).FirstOrDefault() is { } sentence)
      {
        hint = sentence;
      }

      tools.Add(new StudioToolState(tool, false, reason ?? "not_ready", message, hint, missing));
    }

    var version = Text(answer["version"]);
    if (tools.Any(tool => tool.Ready))
    {
      return new StudioState(true, Ready, version, null, null, tools);
    }

    // Studio answers and nothing is ready: the usual cause is one for all tools, and the first tool says it.
    var first = tools[0];
    return new StudioState(true, NoToolReady, version, first.Message, first.Hint, tools);
  }

  private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}

/// <summary>
/// The state of Minnex Studio for the app, kept for a few seconds so that every page can ask for it, and asked of Studio
/// by one call at a time. It never starts Studio. "Check again" asks for a fresh answer.
/// </summary>
internal sealed class StudioStatus(StudioLink link, TimeSpan? keep = null, Func<DateTimeOffset>? utcNow = null)
{
  public static readonly TimeSpan Kept = TimeSpan.FromSeconds(5);

  private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

  private readonly object gate = new();
  private readonly TimeSpan keep = keep ?? Kept;
  private readonly Func<DateTimeOffset> utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  private StudioState? last;
  private DateTimeOffset at;
  private Task<StudioState>? flight;

  /// <summary>The state; <paramref name="fresh"/> skips the kept answer (but joins a question that is on its way).</summary>
  public Task<StudioState> GetAsync(bool fresh, CancellationToken cancellationToken)
  {
    Task<StudioState> task;
    lock (gate)
    {
      if (!fresh && last is not null && utcNow() - at < keep)
      {
        return Task.FromResult(last);
      }

      task = flight ??= Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        return Ask();
      });
    }

    return task.WaitAsync(cancellationToken);
  }

  /// <summary>Forgets the kept answer, after something changed it (a tool that was ready refused a job).</summary>
  public void Forget()
  {
    lock (gate)
    {
      last = null;
    }
  }

  /// <summary>
  /// Asks Studio once. Whatever goes wrong becomes a state the app can show: out of reach, or an answer Photos cannot
  /// read; the question on its way is let go however it ends, so the next caller asks again.
  /// </summary>
  private async Task<StudioState> Ask()
  {
    // One caller leaving never ends the question the others wait for.
    var published = false;
    try
    {
      using var deadline = new CancellationTokenSource(Deadline);
      StudioState state;
      try
      {
        state = StudioState.Of(await link.CallAsync(api => api.StatusAsync(deadline.Token), deadline.Token).ConfigureAwait(false));
      }
      catch (StudioAbsentException ex)
      {
        state = StudioState.Absent(ex.Absence, StudioTools.AbsentState(ex.Absence));
      }
      catch (Exception ex) when (ex is HubApiException { Status: not 200 } or OperationCanceledException)
      {
        Console.Error.WriteLine($"The status of Minnex Studio could not be read: {ex.Message}");
        state = StudioState.Absent(StudioAbsence.Unreachable, StudioTools.AbsentState(StudioAbsence.Unreachable));
      }
      catch (Exception ex)
      {
        // An answer that is not the contract's status (or not JSON at all) is not Studio out of reach.
        Console.Error.WriteLine($"The status of Minnex Studio cannot be read: {ex}");
        state = StudioState.Absent(StudioAbsence.Unreadable, StudioTools.AbsentState(StudioAbsence.Unreadable));
      }

      // The answer is kept and the question let go in one step: a caller that asks fresh after this starts a new
      // question, and never joins one that has ended and takes its older answer.
      lock (gate)
      {
        last = state;
        at = utcNow();
        flight = null;
        published = true;
      }

      return state;
    }
    finally
    {
      if (!published)
      {
        lock (gate)
        {
          flight = null;
        }
      }
    }
  }
}
