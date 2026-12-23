using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>One step of an edit, applied to the picture the steps before it left.</summary>
internal abstract record EditOp
{
  /// <summary>Whether the step changes the picture.</summary>
  public abstract bool Changes { get; }
}

/// <summary>A part of the picture, as fractions of its width and height, from the top left corner.</summary>
internal sealed record CropOp(double X, double Y, double Width, double Height) : EditOp
{
  public override bool Changes => X > 0 || Y > 0 || Width < 1 || Height < 1;
}

/// <summary>
/// A turn: whole quarter turns clockwise, then a straighten angle in degrees (clockwise is positive). A straightened
/// picture is cut to the largest rectangle of its own shape that fits inside the turned picture, unless
/// <see cref="Inscribed"/> is false: the picture then keeps its whole turned frame and the corners are white paper (white
/// in RGB and grey, no ink in CMYK), or clear for a picture with alpha.
/// </summary>
internal sealed record RotateOp(int QuarterTurns, double Degrees, bool Inscribed) : EditOp
{
  public override bool Changes => QuarterTurns != 0 || Degrees != 0;
}

/// <summary>Light in stops: +1 doubles the light of the picture, -1 halves it.</summary>
internal sealed record ExposureOp(double Ev) : EditOp
{
  public override bool Changes => Ev != 0;
}

/// <summary>
/// What an edit does to the original: the steps in the order they are applied. Photos has crop, rotate and exposure only;
/// colour and sharpness are Studio's. A recipe is applied to the original again whenever the edit is shown or made again,
/// so it holds no pixels. Its canonical text is the same for the same edit.
/// </summary>
internal sealed record EditRecipe(IReadOnlyList<EditOp> Ops)
{
  public const int MaxOps = 12;
  public const double MaxStraighten = 45;
  public const double MaxExposure = 3;

  /// <summary>The least share of the picture's width or height a crop keeps.</summary>
  public const double LeastCrop = 0.01;

  private const double Tolerance = 1e-9;

  /// <summary>Whether any step changes the picture.</summary>
  public bool Changes => Ops.Any(op => op.Changes);

  /// <summary>
  /// Reads a recipe: <c>{ "ops": [ { "op": "crop" | "rotate" | "exposure", ... } ] }</c>. A recipe that changes nothing is
  /// refused, unless <paramref name="allowEmpty"/>: the editor asks for the original as a preview before it changes anything.
  /// </summary>
  public static EditRecipe Parse(JsonElement element, string path, bool allowEmpty = false)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      throw new IntentValidationException(path, "The recipe is an object with a list of ops.");
    }

    foreach (var property in element.EnumerateObject())
    {
      if (property.Name != "ops")
      {
        throw new IntentValidationException($"{path}.{property.Name}", $"A recipe has ops only, not '{property.Name}'.");
      }
    }

    if (!element.TryGetProperty("ops", out var list) || list.ValueKind != JsonValueKind.Array)
    {
      throw new IntentValidationException($"{path}.ops", "ops is a list of steps.");
    }

    var steps = list.EnumerateArray().ToArray();
    if (steps.Length > MaxOps)
    {
      throw new IntentValidationException($"{path}.ops", $"A recipe has at most {MaxOps} steps.");
    }

    var ops = new List<EditOp>(steps.Length);
    for (var index = 0; index < steps.Length; index++)
    {
      ops.Add(ParseOp(steps[index], $"{path}.ops[{index.ToString(CultureInfo.InvariantCulture)}]"));
    }

    var recipe = new EditRecipe(ops);
    return recipe.Changes || allowEmpty ? recipe : throw new IntentValidationException($"{path}.ops", "The recipe changes nothing.");
  }

  /// <summary>The recipe as stored and shown: every number rounded to six places, in the order the steps are applied.</summary>
  public JsonObject ToJson()
  {
    var ops = new JsonArray();
    foreach (var op in Ops)
    {
      ops.Add(op switch
      {
        CropOp crop => new JsonObject { ["op"] = "crop", ["x"] = crop.X, ["y"] = crop.Y, ["w"] = crop.Width, ["h"] = crop.Height },
        RotateOp rotate => new JsonObject { ["op"] = "rotate", ["quarterTurns"] = rotate.QuarterTurns, ["degrees"] = rotate.Degrees, ["inscribed"] = rotate.Inscribed },
        ExposureOp exposure => new JsonObject { ["op"] = "exposure", ["ev"] = exposure.Ev },
        _ => throw new InvalidOperationException("Unknown edit step."),
      });
    }

    return new JsonObject { ["ops"] = ops };
  }

  /// <summary>The largest share of its own size that a picture turned by an angle keeps when it is cut to its own shape.</summary>
  public static double InscribedShare(double width, double height, double degrees)
  {
    var radians = Math.Abs(degrees) * Math.PI / 180;
    var c = Math.Cos(radians);
    var s = Math.Sin(radians);
    return Math.Min(width / (width * c + height * s), height / (width * s + height * c));
  }

  private static EditOp ParseOp(JsonElement step, string path)
  {
    if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("op", out var name) || name.ValueKind != JsonValueKind.String)
    {
      throw new IntentValidationException(path, "A step is an object with an op.");
    }

    switch (name.GetString())
    {
      case "crop":
        Only(step, path, "op", "x", "y", "w", "h");
        var x = Number(step, path, "x", 0, 1);
        var y = Number(step, path, "y", 0, 1);
        var w = Number(step, path, "w", LeastCrop, 1);
        var h = Number(step, path, "h", LeastCrop, 1);
        if (x + w > 1 + Tolerance || y + h > 1 + Tolerance)
        {
          throw new IntentValidationException(path, "A crop stays inside the picture.");
        }

        return new CropOp(x, y, Math.Min(w, 1 - x), Math.Min(h, 1 - y));
      case "rotate":
        Only(step, path, "op", "quarterTurns", "degrees", "inscribed");
        var turns = (int)Math.Round(Number(step, path, "quarterTurns", -3, 3, optional: true));
        var degrees = Number(step, path, "degrees", -MaxStraighten, MaxStraighten, optional: true);
        var inscribed = !step.TryGetProperty("inscribed", out var shape) || shape.ValueKind switch
        {
          JsonValueKind.True => true,
          JsonValueKind.False => false,
          _ => throw new IntentValidationException($"{path}.inscribed", "inscribed is true or false."),
        };
        return new RotateOp(((turns % 4) + 4) % 4, degrees, inscribed);
      case "exposure":
        Only(step, path, "op", "ev");
        return new ExposureOp(Number(step, path, "ev", -MaxExposure, MaxExposure));
      default:
        throw new IntentValidationException($"{path}.op", $"'{name.GetString()}' is not a step: crop, rotate or exposure.");
    }
  }

  private static void Only(JsonElement step, string path, params string[] names)
  {
    foreach (var property in step.EnumerateObject())
    {
      if (!names.Contains(property.Name))
      {
        throw new IntentValidationException($"{path}.{property.Name}", $"'{property.Name}' is not a part of this step.");
      }
    }
  }

  private static double Number(JsonElement step, string path, string name, double min, double max, bool optional = false)
  {
    if (!step.TryGetProperty(name, out var value))
    {
      return optional ? 0 : throw new IntentValidationException($"{path}.{name}", $"{name} is required.");
    }

    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || number < min - Tolerance || number > max + Tolerance)
    {
      throw new IntentValidationException($"{path}.{name}", $"{name} is a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
    }

    return Math.Round(Math.Clamp(number, min, max), 6);
  }
}
