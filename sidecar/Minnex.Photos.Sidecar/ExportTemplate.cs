using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The template fields of an export, named from the stored columns of the library, in the order of the export specification.
/// </summary>
internal static class ExportTemplateFields
{
  public static IReadOnlyList<string> All { get; } = new[]
  {
    "year",
    "month",
    "day",
    "date",
    "time",
    "place_country",
    "place_country_code",
    "place_county",
    "place_town",
    "place_local",
    "place",
    "place_feature",
    "place_feature_kind",
    "album",
    "album_folder",
    "person",
    "keyword",
    "camera_make",
    "camera_model",
    "lens",
    "file_name",
    "file_ext",
    "folder",
    "source_folder",
    "title",
    "format",
    "kind",
    "width",
    "height",
    "duration",
  };

  public static string Listed { get; } = string.Join(", ", All);

  private static readonly HashSet<string> Known = new(All, StringComparer.Ordinal);

  public static bool IsField(string name) => Known.Contains(name);
}

/// <summary>One literal or field part of a parsed export template.</summary>
internal readonly record struct ExportTemplatePart(bool IsField, string Text);

/// <summary>
/// A parsed folder or file-name template of an export: literal text and named fields from
/// <see cref="ExportTemplateFields.All"/>. Unknown fields, unmatched braces, folder separators in file-name templates,
/// and dot or backslash folder segments are refused at parse time.
/// </summary>
internal sealed class ExportTemplate
{
  private const string UnmatchedBraceMessage = "The template has a '{' or a '}' that is not part of a field.";
  private const string FileNameSeparatorMessage = @"A file-name template makes a name, not a folder: it holds no '/' or '\'.";

  private ExportTemplate(
      string raw,
      IReadOnlyList<ExportTemplatePart> parts,
      IReadOnlyList<IReadOnlyList<ExportTemplatePart>> segments,
      IReadOnlySet<string> used)
  {
    Raw = raw;
    Parts = parts;
    Segments = segments;
    Used = used;
  }

  public string Raw { get; }

  public IReadOnlyList<ExportTemplatePart> Parts { get; }

  /// <summary>
  /// The slash-separated folder segments of a folder template (omitting an optional trailing slash), or a single
  /// segment holding <see cref="Parts"/> for a file-name template.
  /// </summary>
  public IReadOnlyList<IReadOnlyList<ExportTemplatePart>> Segments { get; }

  public IReadOnlySet<string> Used { get; }

  /// <summary>
  /// Parses <paramref name="text"/> for the request field <paramref name="field"/>, refusing invalid syntax or unknown
  /// fields with <see cref="ExportRefusedException"/>.
  /// </summary>
  public static ExportTemplate Parse(string text, string field, bool fileName)
  {
    ArgumentNullException.ThrowIfNull(text);
    ArgumentNullException.ThrowIfNull(field);

    if (fileName && text.Length == 0)
    {
      throw ExportRefusedException.Invalid(field, $"{field} must not be empty.");
    }

    var parts = new List<ExportTemplatePart>();
    var used = new HashSet<string>(StringComparer.Ordinal);
    var index = 0;
    while (index < text.Length)
    {
      var brace = text.IndexOfAny(new[] { '{', '}' }, index);
      if (brace < 0)
      {
        AddLiteral(parts, text[index..], field, fileName);
        break;
      }

      if (brace > index)
      {
        AddLiteral(parts, text[index..brace], field, fileName);
      }

      if (text[brace] == '}')
      {
        throw ExportRefusedException.Invalid(field, UnmatchedBraceMessage);
      }

      var close = text.IndexOf('}', brace + 1);
      if (close < 0)
      {
        throw ExportRefusedException.Invalid(field, UnmatchedBraceMessage);
      }

      var name = text[(brace + 1)..close];
      if (name.Length == 0 || name.Contains('{'))
      {
        throw ExportRefusedException.Invalid(field, UnmatchedBraceMessage);
      }

      if (!ExportTemplateFields.IsField(name))
      {
        throw ExportRefusedException.Invalid(field, $"'{{{name}}}' is not a template field. The fields are: {ExportTemplateFields.Listed}.");
      }

      parts.Add(new ExportTemplatePart(true, name));
      used.Add(name);
      index = close + 1;
    }

    var segments = fileName
        ? (parts.Count == 0 ? Array.Empty<IReadOnlyList<ExportTemplatePart>>() : new IReadOnlyList<ExportTemplatePart>[] { parts })
        : SplitAndValidateFolderSegments(parts, field);

    return new ExportTemplate(text, parts, segments, used);
  }

  /// <summary>Replaces each field part with its stored value from <paramref name="values"/>; missing values render empty.</summary>
  public string Render(IReadOnlyDictionary<string, string> values)
  {
    if (Parts.Count == 0)
    {
      return string.Empty;
    }

    if (Parts.Count == 1)
    {
      var single = Parts[0];
      return single.IsField ? (values.TryGetValue(single.Text, out var found) ? found : string.Empty) : single.Text;
    }

    var rendered = new StringBuilder();
    foreach (var part in Parts)
    {
      if (!part.IsField)
      {
        rendered.Append(part.Text);
      }
      else if (values.TryGetValue(part.Text, out var found))
      {
        rendered.Append(found);
      }
    }

    return rendered.ToString();
  }

  private static void AddLiteral(List<ExportTemplatePart> parts, string literal, string field, bool fileName)
  {
    if (fileName && (literal.Contains('/') || literal.Contains('\\')))
    {
      throw ExportRefusedException.Invalid(field, FileNameSeparatorMessage);
    }

    parts.Add(new ExportTemplatePart(false, literal));
  }

  private static IReadOnlyList<IReadOnlyList<ExportTemplatePart>> SplitAndValidateFolderSegments(List<ExportTemplatePart> parts, string field)
  {
    var segments = new List<IReadOnlyList<ExportTemplatePart>>();
    var current = new List<ExportTemplatePart>();

    void FinishSegment()
    {
      if (current.Count == 0)
      {
        return;
      }

      ValidateFolderSegment(current, field);
      segments.Add(current.ToArray());
      current.Clear();
    }

    foreach (var part in parts)
    {
      if (part.IsField)
      {
        current.Add(part);
        continue;
      }

      var pieces = part.Text.Split('/');
      for (var piece = 0; piece < pieces.Length; piece++)
      {
        if (piece > 0)
        {
          FinishSegment();
        }

        if (pieces[piece].Length > 0)
        {
          current.Add(new ExportTemplatePart(false, pieces[piece]));
        }
      }
    }

    FinishSegment();
    return segments;
  }

  private static void ValidateFolderSegment(List<ExportTemplatePart> segment, string field)
  {
    var hasField = false;
    var hasBackslash = false;
    foreach (var part in segment)
    {
      if (part.IsField)
      {
        hasField = true;
      }
      else if (part.Text.Contains('\\'))
      {
        hasBackslash = true;
      }
    }

    if (hasBackslash)
    {
      throw ExportRefusedException.Invalid(field, $"'{FormatSegment(segment)}' is not a folder name.");
    }

    if (!hasField)
    {
      var literal = string.Concat(segment.Select(part => part.Text));
      if (literal is "." or "..")
      {
        throw ExportRefusedException.Invalid(field, $"'{literal}' is not a folder name.");
      }
    }
  }

  private static string FormatSegment(List<ExportTemplatePart> segment)
  {
    var text = new StringBuilder();
    foreach (var part in segment)
    {
      if (part.IsField)
      {
        text.Append('{').Append(part.Text).Append('}');
      }
      else
      {
        text.Append(part.Text);
      }
    }

    return text.ToString();
  }
}
