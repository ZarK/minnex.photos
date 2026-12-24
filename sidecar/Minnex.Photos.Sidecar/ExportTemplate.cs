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
    "counter",
  };

  public static string Listed { get; } = string.Join(", ", All);

  private static readonly HashSet<string> Known = new(All, StringComparer.Ordinal);

  public static bool IsField(string name) => Known.Contains(name);
}

/// <summary>One literal or field part of a parsed export template.</summary>
internal readonly record struct ExportTemplatePart(bool IsField, string Text);

/// <summary>The sanitized relative folder path rendered from a folder template for one photo.</summary>
/// <param name="Path">Slash-separated relative folder path, or empty when the photo goes directly in the export folder.</param>
/// <param name="FallbackToRoot">True when the folder template had segments, but every segment rendered empty for this photo.</param>
/// <param name="Shortened">True when any folder segment was shortened to fit file-system length limits.</param>
internal readonly record struct ExportRenderedFolder(string Path, bool FallbackToRoot, bool Shortened);

/// <summary>The sanitized base file name (without extension) rendered from a file-name template for one photo.</summary>
/// <param name="BaseName">Sanitized base name, or empty when the template produced no usable name for this photo.</param>
/// <param name="Shortened">True when the base name was shortened to fit file-system length limits.</param>
internal readonly record struct ExportRenderedFileName(string BaseName, bool Shortened);

/// <summary>
/// A parsed folder or file-name template of an export: literal text and named fields from
/// <see cref="ExportTemplateFields.All"/>. Unknown fields, unmatched braces, folder separators in file-name templates,
/// and dot or backslash folder segments are refused at parse time.
/// </summary>
internal sealed class ExportTemplate
{
  private const string UnmatchedBraceMessage = "The template has a '{' or a '}' that is not part of a field.";
  private const string FileNameSeparatorMessage = @"A file-name template makes a name, not a folder: it holds no '/' or '\'.";

  /// <summary>
  /// Safe UTF-8 byte cap for a rendered folder segment, well below the 255-byte component limit of APFS, ext4, and NTFS.
  /// </summary>
  internal const int MaxFolderSegmentBytes = 120;

  /// <summary>
  /// Safe UTF-8 byte cap for a rendered file base name, leaving generous headroom for numbered suffixes like
  /// <c> (9999)</c>, file extensions, <c>.xmp</c> sidecar extensions, and atomic <c>.{guid}.staged</c> temp names
  /// (up to ~65 bytes combined) within the 255-byte component limit of APFS, ext4, and NTFS.
  /// </summary>
  internal const int MaxFileBaseNameBytes = 160;

  /// <summary>Fallback stem used only if both a rendered file-name template and the photo's original name sanitize to empty.</summary>
  internal const string FallbackFileBaseName = "photo";

  /// <summary>Template fields whose values legitimately carry <c>/</c> subfolder separators when used inside a folder template.</summary>
  private static readonly HashSet<string> PathCapableFields = new(StringComparer.Ordinal) { "folder", "album_folder" };

  /// <summary>Names Windows reserves for devices, alone or before a dot.</summary>
  private static readonly HashSet<string> WindowsDeviceNames = new(
      new[] { "CON", "PRN", "AUX", "NUL" }.Concat(Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })),
      StringComparer.OrdinalIgnoreCase);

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

  /// <summary>
  /// Renders a folder template for one photo, cleaning dangling separators around missing fields, sanitizing illegal
  /// file-system characters and Windows reserved device names, and capping each segment to
  /// <see cref="MaxFolderSegmentBytes"/> UTF-8 bytes.
  /// </summary>
  public ExportRenderedFolder RenderFolder(IReadOnlyDictionary<string, string> values)
  {
    if (Segments.Count == 0)
    {
      return new ExportRenderedFolder(string.Empty, FallbackToRoot: false, Shortened: false);
    }

    var renderedSegments = new List<string>(Segments.Count);
    var shortened = false;
    foreach (var segment in Segments)
    {
      var hasPathField = false;
      foreach (var part in segment)
      {
        if (part.IsField && PathCapableFields.Contains(part.Text))
        {
          hasPathField = true;
          break;
        }
      }

      var raw = RenderSegmentParts(segment, values, allowPathCapableSlashes: hasPathField);
      if (raw.Length == 0)
      {
        continue;
      }

      if (hasPathField)
      {
        foreach (var piece in raw.Split('/'))
        {
          var clean = SanitizeSegment(piece, MaxFolderSegmentBytes, out var pieceShortened);
          if (clean.Length > 0)
          {
            renderedSegments.Add(clean);
            shortened |= pieceShortened;
          }
        }
      }
      else
      {
        var clean = SanitizeSegment(raw, MaxFolderSegmentBytes, out var segShortened);
        if (clean.Length > 0)
        {
          renderedSegments.Add(clean);
          shortened |= segShortened;
        }
      }
    }

    return renderedSegments.Count == 0
        ? new ExportRenderedFolder(string.Empty, FallbackToRoot: true, Shortened: shortened)
        : new ExportRenderedFolder(string.Join('/', renderedSegments), FallbackToRoot: false, Shortened: shortened);
  }

  /// <summary>
  /// Renders a file-name template for one photo (base name without extension), cleaning dangling separators around
  /// missing fields, sanitizing illegal file-system characters and Windows reserved device names, and capping the base
  /// name to <see cref="MaxFileBaseNameBytes"/> UTF-8 bytes. Returns empty when no usable name remains.
  /// </summary>
  public ExportRenderedFileName RenderFileName(IReadOnlyDictionary<string, string> values)
  {
    if (Parts.Count == 0)
    {
      return new ExportRenderedFileName(string.Empty, Shortened: false);
    }

    var raw = RenderSegmentParts(Parts, values, allowPathCapableSlashes: false);
    var clean = SanitizeSegment(raw, MaxFileBaseNameBytes, out var shortened);
    return new ExportRenderedFileName(clean, shortened);
  }

  /// <summary>Sanitizes a fallback file base name (such as a photo's original file name) under the same safety rules.</summary>
  public static string SanitizeFileBaseName(string? value, out bool shortened) =>
      SanitizeSegment(value ?? string.Empty, MaxFileBaseNameBytes, out shortened);

  private static string RenderSegmentParts(
      IReadOnlyList<ExportTemplatePart> parts,
      IReadOnlyDictionary<string, string> values,
      bool allowPathCapableSlashes)
  {
    var pieces = new List<SegmentPiece>(parts.Count * 2);
    var anyMissing = false;

    foreach (var part in parts)
    {
      if (part.IsField)
      {
        var allowSlashes = allowPathCapableSlashes && PathCapableFields.Contains(part.Text);
        var raw = values.TryGetValue(part.Text, out var found) ? found : string.Empty;
        var cleaned = SanitizeFieldValue(raw, allowSlashes);
        if (cleaned.Length == 0)
        {
          pieces.Add(new SegmentPiece(PieceKind.Missing, string.Empty));
          anyMissing = true;
        }
        else
        {
          pieces.Add(new SegmentPiece(PieceKind.Content, cleaned));
        }

        continue;
      }

      AppendLiteralPieces(pieces, part.Text);
    }

    if (!anyMissing)
    {
      var direct = new StringBuilder();
      foreach (var piece in pieces)
      {
        direct.Append(piece.Text);
      }

      return direct.ToString();
    }

    var output = new StringBuilder();
    var index = 0;
    while (index < pieces.Count)
    {
      if (pieces[index].Kind == PieceKind.Content)
      {
        output.Append(pieces[index].Text);
        index++;
        continue;
      }

      var start = index;
      var runHasMissing = false;
      while (index < pieces.Count && pieces[index].Kind != PieceKind.Content)
      {
        if (pieces[index].Kind == PieceKind.Missing)
        {
          runHasMissing = true;
        }

        index++;
      }

      if (!runHasMissing)
      {
        for (var at = start; at < index; at++)
        {
          output.Append(pieces[at].Text);
        }

        continue;
      }

      // Drop separators around missing fields at the start or end of a segment.
      if (start == 0 || index == pieces.Count)
      {
        continue;
      }

      // Between two present pieces, collapse multiple separators around missing fields into one clean separator.
      var joiner = PickJoinSeparator(pieces, start, index);
      if (joiner.Length > 0)
      {
        output.Append(joiner);
      }
    }

    return output.ToString();
  }

  private static void AppendLiteralPieces(List<SegmentPiece> pieces, string literal)
  {
    if (literal.Length == 0)
    {
      return;
    }

    var firstContent = 0;
    while (firstContent < literal.Length && IsSeparatorOrWrapper(literal[firstContent]))
    {
      firstContent++;
    }

    if (firstContent == literal.Length)
    {
      pieces.Add(new SegmentPiece(PieceKind.Separator, literal));
      return;
    }

    var lastContent = literal.Length - 1;
    while (lastContent > firstContent && IsSeparatorOrWrapper(literal[lastContent]))
    {
      lastContent--;
    }

    if (firstContent > 0)
    {
      pieces.Add(new SegmentPiece(PieceKind.Separator, literal[..firstContent]));
    }

    pieces.Add(new SegmentPiece(PieceKind.Content, literal[firstContent..(lastContent + 1)]));

    if (lastContent + 1 < literal.Length)
    {
      pieces.Add(new SegmentPiece(PieceKind.Separator, literal[(lastContent + 1)..]));
    }
  }

  private static string PickJoinSeparator(List<SegmentPiece> pieces, int start, int end)
  {
    var sawSpace = false;
    for (var at = start; at < end; at++)
    {
      if (pieces[at].Kind != PieceKind.Separator)
      {
        continue;
      }

      var raw = pieces[at].Text;
      var stripped = new StringBuilder(raw.Length);
      foreach (var c in raw)
      {
        if (char.IsWhiteSpace(c))
        {
          sawSpace = true;
        }

        if (!IsWrapperChar(c))
        {
          stripped.Append(c);
        }
      }

      if (stripped.Length > 0)
      {
        return stripped.ToString();
      }
    }

    return sawSpace ? " " : string.Empty;
  }

  private static string SanitizeFieldValue(string raw, bool allowSlashes)
  {
    if (string.IsNullOrWhiteSpace(raw))
    {
      return string.Empty;
    }

    if (allowSlashes)
    {
      var segments = new List<string>();
      foreach (var piece in raw.Replace('\\', '/').Split('/'))
      {
        var cleaned = SanitizeSingleFieldText(piece);
        if (cleaned.Length > 0)
        {
          segments.Add(cleaned);
        }
      }

      return segments.Count == 0 ? string.Empty : string.Join('/', segments);
    }

    return SanitizeSingleFieldText(raw);
  }

  private static string SanitizeSingleFieldText(string raw)
  {
    var changedIllegal = false;
    var startedWithDotOrSlash = raw.Length > 0 && (raw[0] is '.' or '/' or '\\');
    var cleaned = CleanCharacters(raw, out changedIllegal);
    cleaned = cleaned.Trim(' ', '.');
    if (startedWithDotOrSlash)
    {
      cleaned = cleaned.TrimStart('-').Trim(' ', '.');
    }

    if (cleaned.Length == 0)
    {
      return string.Empty;
    }

    if (changedIllegal && !ContainsLetterOrDigit(cleaned))
    {
      return string.Empty;
    }

    return cleaned;
  }

  private static string SanitizeSegment(string raw, int maxBytes, out bool shortened)
  {
    shortened = false;
    if (string.IsNullOrWhiteSpace(raw))
    {
      return string.Empty;
    }

    var cleaned = CleanCharacters(raw, out _).Trim(' ', '.');
    if (cleaned.Length == 0)
    {
      return string.Empty;
    }

    cleaned = EscapeWindowsDeviceName(cleaned);
    if (Encoding.UTF8.GetByteCount(cleaned) > maxBytes)
    {
      cleaned = TruncateUtf8(cleaned, maxBytes);
      cleaned = EscapeWindowsDeviceName(cleaned);
      shortened = true;
    }

    return cleaned;
  }

  private static string CleanCharacters(string raw, out bool changedIllegal)
  {
    changedIllegal = false;
    var sb = new StringBuilder(raw.Length);
    var prevSpace = false;
    foreach (var c in raw)
    {
      if (c is '\r' or '\n' or '\t')
      {
        if (!prevSpace && sb.Length > 0)
        {
          sb.Append(' ');
          prevSpace = true;
        }

        changedIllegal = true;
        continue;
      }

      if (c < ' ' || c == '\x7f')
      {
        changedIllegal = true;
        continue;
      }

      if (c is '/' or '\\' or ':' or '|')
      {
        sb.Append('-');
        prevSpace = false;
        changedIllegal = true;
        continue;
      }

      if (c is '*' or '?' or '"' or '<' or '>')
      {
        changedIllegal = true;
        continue;
      }

      if (c == ' ')
      {
        if (!prevSpace && sb.Length > 0)
        {
          sb.Append(' ');
          prevSpace = true;
        }

        continue;
      }

      sb.Append(c);
      prevSpace = false;
    }

    return sb.ToString().Trim();
  }

  private static string EscapeWindowsDeviceName(string name)
  {
    if (name.Length == 0)
    {
      return name;
    }

    var dot = name.IndexOf('.');
    var stem = dot < 0 ? name : name[..dot];
    return WindowsDeviceNames.Contains(stem) ? "_" + name : name;
  }

  /// <summary>
  /// Truncates <paramref name="value"/> to at most <paramref name="maxBytes"/> UTF-8 bytes on a Unicode scalar boundary,
  /// preferring a clean comma or space boundary near the end so multi-person or titled names stay readable.
  /// </summary>
  private static string TruncateUtf8(string value, int maxBytes)
  {
    var bytes = 0;
    var cutIndex = 0;
    var preferredCut = -1;
    var minPreferredBytes = (int)(maxBytes * 0.65);

    var index = 0;
    while (index < value.Length)
    {
      var status = Rune.DecodeFromUtf16(value.AsSpan(index), out var rune, out var charsConsumed);
      if (status != System.Buffers.OperationStatus.Done || charsConsumed <= 0)
      {
        index++;
        continue;
      }

      var runeBytes = rune.Utf8SequenceLength;
      if (bytes + runeBytes > maxBytes)
      {
        break;
      }

      if (bytes >= minPreferredBytes && (rune.Value is ',' or ' ' or ';'))
      {
        preferredCut = index;
      }

      bytes += runeBytes;
      index += charsConsumed;
      cutIndex = index;
    }

    var targetCut = preferredCut > 0 ? preferredCut : cutIndex;
    var trimmed = value[..targetCut].TrimEnd(' ', '.', ',', ';', '-', '_');
    if (trimmed.Length == 0 && cutIndex > 0)
    {
      trimmed = value[..cutIndex].Trim(' ', '.');
    }

    return trimmed;
  }

  private static bool ContainsLetterOrDigit(string text)
  {
    foreach (var c in text)
    {
      if (char.IsLetterOrDigit(c))
      {
        return true;
      }
    }

    return false;
  }

  private static bool IsSeparatorOrWrapper(char c) => IsSeparatorChar(c) || IsWrapperChar(c);

  private static bool IsSeparatorChar(char c) => char.IsWhiteSpace(c) || c is '_' or '-' or '.' or ',' or ';' or ':' or '+';

  private static bool IsWrapperChar(char c) => c is '(' or ')' or '[' or ']';

  private enum PieceKind
  {
    Content,
    Separator,
    Missing,
  }

  private readonly record struct SegmentPiece(PieceKind Kind, string Text);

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
