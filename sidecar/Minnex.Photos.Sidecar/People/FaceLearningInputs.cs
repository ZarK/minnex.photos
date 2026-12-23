using System.Globalization;

namespace Minnex.Photos.Sidecar.People;

/// <summary>Expression and eyewear visual quality signals for one detected face, used by portrait and collage ranking.</summary>
public readonly record struct FaceVisualQuality(
        bool HasExpression,
        bool NotFitted,
        float EyesOpen,
        float Smile,
        float Gaze,
        bool Sunglasses);

/// <summary>
/// The detected faces learning works on, as parallel arrays indexed by face ordinal. Manual faces (boxes the user
/// drew) have no embedding and take no part in learning; they are not in this set.
/// Box values are [centre x, centre y, width, height] as fractions of the detection picture.
/// </summary>
public sealed class FaceLearningFaces
{
  public FaceLearningFaces(
          FaceEmbeddingMatrix embeddings,
          int[] item,
          int[] px,
          float[] score,
          float[] sharpness,
          float[] yaw,
          float[]? boxes = null,
          byte[]? set = null,
          float[]? ageEst = null,
          float[]? ageSd = null,
          bool[]? isTier2Age = null,
          FaceVisualQuality[]? visualQuality = null)
  {
    ArgumentNullException.ThrowIfNull(embeddings);
    var count = embeddings.Count;
    if (item.Length != count || px.Length != count || score.Length != count || sharpness.Length != count || yaw.Length != count)
    {
      throw new ArgumentException("Every face array must hold one value per face.");
    }

    if (boxes is not null && boxes.Length != count * 4)
    {
      throw new ArgumentException("Face boxes must hold four values per face.", nameof(boxes));
    }

    if (set is not null && set.Length != count)
    {
      throw new ArgumentException("Every face needs its learning set.", nameof(set));
    }

    if (ageEst is not null && ageEst.Length != count)
    {
      throw new ArgumentException("Age estimates must hold one value per face.", nameof(ageEst));
    }

    if (ageSd is not null && ageSd.Length != count)
    {
      throw new ArgumentException("Age standard deviations must hold one value per face.", nameof(ageSd));
    }

    if (isTier2Age is not null && isTier2Age.Length != count)
    {
      throw new ArgumentException("Tier 2 age flags must hold one value per face.", nameof(isTier2Age));
    }

    if (visualQuality is not null && visualQuality.Length != count)
    {
      throw new ArgumentException("Visual quality entries must hold one value per face.", nameof(visualQuality));
    }

    Embeddings = embeddings;
    Item = item;
    Px = px;
    Score = score;
    Sharpness = sharpness;
    Yaw = yaw;
    Boxes = boxes;
    Set = set;
    AgeEst = ageEst;
    AgeSd = ageSd;
    IsTier2Age = isTier2Age;
    VisualQuality = visualQuality;
  }

  public FaceEmbeddingMatrix Embeddings { get; }

  public int Count => Embeddings.Count;

  /// <summary>The minnex item ordinal each face is in.</summary>
  public int[] Item { get; }

  /// <summary>The shorter side of the face box in pixels of the detection picture.</summary>
  public int[] Px { get; }

  public float[] Score { get; }

  public float[] Sharpness { get; }

  public float[] Yaw { get; }

  public float[]? Boxes { get; }

  /// <summary>The learning set of each face (<see cref="FaceSetKind"/>); null when every face is a person's.</summary>
  public byte[]? Set { get; }

  /// <summary>Continuous estimated age in years per face (NaN when absent), or null if no age readings are loaded.</summary>
  public float[]? AgeEst { get; }

  /// <summary>Estimated age uncertainty (1-sigma years) per face (NaN when absent), or null if not loaded.</summary>
  public float[]? AgeSd { get; }

  /// <summary>Whether each face's age estimate came from a dedicated Tier 2 age model.</summary>
  public bool[]? IsTier2Age { get; }

  /// <summary>Expression and eyewear visual quality per face, or null when not loaded.</summary>
  public FaceVisualQuality[]? VisualQuality { get; }

  /// <summary>Reads a face's Tier 2 continuous age estimate and uncertainty when present and finite.</summary>
  public bool TryGetTier2Age(int face, out float ageEst, out float ageSd)
  {
    if (IsTier2Age is not null && AgeEst is not null && AgeSd is not null
        && (uint)face < (uint)IsTier2Age.Length
        && IsTier2Age[face]
        && float.IsFinite(AgeEst[face]) && AgeEst[face] >= 0f
        && float.IsFinite(AgeSd[face]) && AgeSd[face] > 0f)
    {
      ageEst = AgeEst[face];
      ageSd = AgeSd[face];
      return true;
    }

    ageEst = 0f;
    ageSd = 0f;
    return false;
  }

  /// <summary>The learning set of a face.</summary>
  public FaceSetKind SetOf(int face) => Set is null ? Embeddings.SetOf(face) : (FaceSetKind)Set[face];

  /// <summary>The faces of each minnex item, from the face arrays.</summary>
  public FaceItemIndex BuildItemIndex(int itemCount)
  {
    var offsets = new int[itemCount + 1];
    foreach (var item in Item)
    {
      offsets[item + 1]++;
    }

    for (var i = 0; i < itemCount; i++)
    {
      offsets[i + 1] += offsets[i];
    }

    var cursor = offsets.AsSpan(0, itemCount).ToArray();
    var faces = new int[Count];
    for (var face = 0; face < Count; face++)
    {
      faces[cursor[Item[face]]++] = face;
    }

    return new FaceItemIndex(offsets, faces);
  }
}

public sealed class FaceItemIndex
{
  private readonly int[] offsets;
  private readonly int[] faces;

  internal FaceItemIndex(int[] offsets, int[] faces)
  {
    this.offsets = offsets;
    this.faces = faces;
  }

  public ReadOnlySpan<int> FacesOf(int item) => faces.AsSpan(offsets[item], offsets[item + 1] - offsets[item]);
}

/// <summary>
/// A minnex item that is a photo of a screen or of a print, or a collage the user marked: its date says nothing about
/// when a face looked like that. A collage can hold one person on many faces.
/// </summary>
public enum CaptureSurface : byte
{
  None = 0,
  Screen = 1,
  Print = 2,
  Collage = 3,
}

/// <summary>
/// What learning needs to know about one minnex item. The capture time is the effective capture time as local
/// wall-clock time, or null without a date. The moment keys (capture second, stack, near-duplicate group) are
/// null when the item has none; a missing key never matches another item's.
/// </summary>
public readonly record struct FaceLearningItem(
        DateTime? CaptureTime,
        long? CaptureSecond = null,
        long? StackId = null,
        long? DuplicateGroupId = null,
        CaptureSurface Surface = CaptureSurface.None,
        bool ReliableCaptureTime = true,
        float Lightness = float.NaN,
        float PickScore = float.NaN);

/// <summary>A birth or death value: a year alone, or a full date.</summary>
public readonly record struct LifeDate(int Year, int Month, int Day)
{
  public bool IsYearOnly => Month == 0;

  public static LifeDate? Parse(string? value) => TryParse(value, out var date) ? date : null;

  public static bool TryParse(string? value, out LifeDate date)
  {
    date = default;
    if (string.IsNullOrWhiteSpace(value))
    {
      return false;
    }

    var text = value.Trim();
    if (text.Length == 4 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year >= 1)
    {
      date = new LifeDate(year, 0, 0);
      return true;
    }

    if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
    {
      date = new LifeDate(full.Year, full.Month, full.Day);
      return true;
    }

    return false;
  }

  /// <summary>The first moment the value covers: a year alone counts from 1 January.</summary>
  public DateTime FirstMoment => IsYearOnly ? new DateTime(Year, 1, 1) : new DateTime(Year, Month, Day);

  /// <summary>The last moment the value covers: a year alone counts to 31 December, a date to the end of that day.</summary>
  public DateTime LastMoment => (IsYearOnly ? new DateTime(Year, 12, 31) : new DateTime(Year, Month, Day)).AddDays(1).AddTicks(-1);

  /// <summary>The value's month as "YYYY-MM"; a year alone is January as a start and December as an end.</summary>
  public string MonthAsStart => $"{Year:D4}-{(IsYearOnly ? 1 : Month):D2}";

  public string MonthAsEnd => $"{Year:D4}-{(IsYearOnly ? 12 : Month):D2}";

  public override string ToString() => IsYearOnly ? $"{Year:D4}" : $"{Year:D4}-{Month:D2}-{Day:D2}";
}

/// <summary>
/// A person as learning sees them. Active is false for a person who is merged into another or removed; the caller
/// resolves merged ids to the person they were merged into before handing answers in. Pet tells the kind: a person
/// owns people's faces, a pet animal faces of every detected species. Species is the animal set of a pet's species,
/// null for a person and for a pet whose species is not set or is one no set learns; it ranks, it never decides.
/// </summary>
public readonly record struct LearningPerson(bool Active, LifeDate? Born = null, LifeDate? Died = null, bool Pet = false, FaceSetKind? Species = null)
{
  /// <summary>Whether the person can own a face of the set: active, and of its kind (a pet for an animal face, a person for a person's).</summary>
  public bool Fits(FaceSetKind faceSet) => Active && Pet == (faceSet != FaceSetKind.Person);

  /// <summary>Whether the person is a pet whose species is the detected species of faces of the set.</summary>
  public bool SameSpecies(FaceSetKind faceSet) => Pet && Species == faceSet;

  /// <summary>The person's exact age in years at <paramref name="captureTime"/> when <see cref="Born"/> is known, else null.</summary>
  public double? AgeAt(DateTime captureTime)
  {
    if (Born is not { } born)
    {
      return null;
    }

    var bornFrac = born.IsYearOnly ? born.Year + 0.5 : born.Year + ((born.Month - 0.5) / 12.0);
    var capFrac = captureTime.Year + ((captureTime.Month - 0.5) / 12.0);
    return capFrac - bornFrac;
  }

  /// <summary>Whether the person can be in a photo taken then. Without a time, or for a photo of a screen or print, anyone can.</summary>
  public bool CanAppearAt(DateTime? captureTime, CaptureSurface surface)
  {
    if (captureTime is not { } time || surface != CaptureSurface.None)
    {
      return true;
    }

    return (Born is not { } born || time >= born.FirstMoment) && (Died is not { } died || time <= died.LastMoment);
  }
}
