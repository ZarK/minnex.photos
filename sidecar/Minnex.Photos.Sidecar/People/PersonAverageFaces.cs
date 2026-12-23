using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// Each person's average face: the normalised sum of their reference faces' unit embeddings, with the number of
/// reference faces. Reference faces are faces the user named and faces a metadata region names; automatic names
/// never count, so the engine never learns from its own guesses. Kept as running sums so that an answer updates
/// one person without a pass over every face.
/// </summary>
public sealed class PersonAverageFaces
{
  private const int D = FaceEmbeddingMatrix.Dimensions;
  private readonly FaceEmbeddingMatrix embeddings;
  private float[] sums;
  private float[] averages;
  private int[] counts;
  private bool[] dirty;
  private FaceSetKind[] setOf;

  public PersonAverageFaces(FaceEmbeddingMatrix embeddings, int personCount)
  {
    this.embeddings = embeddings;
    sums = new float[personCount * D];
    averages = new float[personCount * D];
    counts = new int[personCount];
    dirty = new bool[personCount];
    setOf = new FaceSetKind[personCount];
  }

  public int PersonCount => counts.Length;

  public static PersonAverageFaces Build(FaceEmbeddingMatrix embeddings, int personCount, ReadOnlySpan<int> owner, ReadOnlySpan<FaceOwnerSource> source)
  {
    var result = new PersonAverageFaces(embeddings, personCount);
    for (var face = 0; face < owner.Length; face++)
    {
      if (IsReference(source[face]) && owner[face] >= 0)
      {
        result.Add(owner[face], face);
      }
    }

    return result;
  }

  public static bool IsReference(FaceOwnerSource source) => source is FaceOwnerSource.User or FaceOwnerSource.Metadata;

  /// <summary>The number of reference faces a person has.</summary>
  public int ReferenceCount(int person) => person < counts.Length ? counts[person] : 0;

  public bool HasAverage(int person) => ReferenceCount(person) > 0;

  public void Add(int person, int face)
  {
    EnsureCapacity(person + 1);
    embeddings.AddUnit(sums.AsSpan(person * D, D), face);
    counts[person]++;
    setOf[person] = embeddings.SetOf(face);
    dirty[person] = true;
  }

  public void Remove(int person, int face)
  {
    embeddings.AddUnit(sums.AsSpan(person * D, D), face, -1f);
    counts[person]--;
    if (counts[person] == 0)
    {
      // Start clean, so rounding left from additions and removals never lingers in an empty sum.
      sums.AsSpan(person * D, D).Clear();
    }

    dirty[person] = true;
  }

  /// <summary>The person's average face, unit length; empty when the person has no reference faces.</summary>
  public ReadOnlySpan<float> Average(int person)
  {
    if (!HasAverage(person))
    {
      return [];
    }

    var average = averages.AsSpan(person * D, D);
    if (dirty[person])
    {
      sums.AsSpan(person * D, D).CopyTo(average);
      FaceEmbeddingMatrix.Normalize(average);
      dirty[person] = false;
    }

    return average;
  }

  /// <summary>Brings every changed average up to date, so that readers on several threads see settled values.</summary>
  public void Settle()
  {
    for (var person = 0; person < counts.Length; person++)
    {
      _ = Average(person);
    }
  }

  /// <summary>Cosine likeness of a unit vector to one person's settled average face, or NaN when they have none.</summary>
  public float Dot(ReadOnlySpan<float> unit, int person) =>
      HasAverage(person) ? TensorPrimitives.Dot(unit, Average(person)) : float.NaN;

  /// <summary>
  /// Cosine likeness of <paramref name="face"/> to <paramref name="person"/>'s other reference faces (excluding
  /// <paramref name="face"/> itself when <paramref name="isReference"/> is true). Returns 1 when the person has no
  /// other reference face yet, and fills <paramref name="unit"/> with the face's unit vector.
  /// </summary>
  public float LeaveOneOutLikeness(int face, int person, bool isReference, Span<float> unit, Span<float> scratch)
  {
    embeddings.CopyUnit(face, unit);
    if (!HasAverage(person))
    {
      return 1f;
    }

    if (!isReference)
    {
      return TensorPrimitives.Dot(unit, Average(person));
    }

    if (counts[person] <= 1)
    {
      return 1f;
    }

    TensorPrimitives.Subtract(sums.AsSpan(person * D, D), unit, scratch);
    var length = TensorPrimitives.Norm(scratch);
    return length > 0f ? TensorPrimitives.Dot(unit, scratch) / length : 1f;
  }

  /// <summary>
  /// The person of a learning set whose average face a unit vector of that set is most like, that likeness, and the
  /// margin to the next person (the best plus one when only one person has an average face). Persons of other sets
  /// are never compared. Call <see cref="Settle"/> first when reading from several threads.
  /// </summary>
  public PersonLikeness Likeness(ReadOnlySpan<float> unit, int skipPerson = -1, FaceSetKind set = FaceSetKind.Person)
  {
    var best = -1f;
    var second = -1f;
    var who = -1;
    for (var person = 0; person < counts.Length; person++)
    {
      if (person == skipPerson || counts[person] == 0 || setOf[person] != set)
      {
        continue;
      }

      var value = TensorPrimitives.Dot(unit, Average(person));
      if (value > best)
      {
        second = best;
        best = value;
        who = person;
      }
      else if (value > second)
      {
        second = value;
      }
    }

    return new PersonLikeness(who, best, best - second);
  }

  /// <summary>
  /// The person of a learning set matched by <paramref name="include"/> whose average face a unit vector of that set is
  /// most like, that likeness, and the margin to the next included person.
  /// </summary>
  public PersonLikeness Likeness(ReadOnlySpan<float> unit, Func<int, bool> include, FaceSetKind set = FaceSetKind.Person)
  {
    ArgumentNullException.ThrowIfNull(include);
    var best = -1f;
    var second = -1f;
    var who = -1;
    for (var person = 0; person < counts.Length; person++)
    {
      if (counts[person] == 0 || setOf[person] != set || !include(person))
      {
        continue;
      }

      var value = TensorPrimitives.Dot(unit, Average(person));
      if (value > best)
      {
        second = best;
        best = value;
        who = person;
      }
      else if (value > second)
      {
        second = value;
      }
    }

    return new PersonLikeness(who, best, best - second);
  }

  /// <summary>
  /// Highest cosine likeness to any other included person's average face in <paramref name="set"/>, stopping early
  /// as soon as a competitor exceeds <paramref name="stopAbove"/>. Returns -1 when no other person has an average.
  /// </summary>
  public float MaxOtherWithEarlyExit(
      ReadOnlySpan<float> unit,
      int skipPerson,
      float stopAbove,
      Func<int, bool> include,
      FaceSetKind set = FaceSetKind.Person)
  {
    ArgumentNullException.ThrowIfNull(include);
    var best = -1f;
    for (var person = 0; person < counts.Length; person++)
    {
      if (person == skipPerson || counts[person] == 0 || setOf[person] != set || !include(person))
      {
        continue;
      }

      var value = TensorPrimitives.Dot(unit, Average(person));
      if (value > best)
      {
        best = value;
        if (best > stopAbove)
        {
          return best;
        }
      }
    }

    return best;
  }

  private void EnsureCapacity(int personCount)
  {
    if (personCount <= counts.Length)
    {
      return;
    }

    var size = Math.Max(personCount, counts.Length * 2);
    Array.Resize(ref sums, size * D);
    Array.Resize(ref averages, size * D);
    Array.Resize(ref counts, size);
    Array.Resize(ref dirty, size);
    Array.Resize(ref setOf, size);
  }
}

/// <summary>The most alike person, the likeness and the margin over the next person.</summary>
public readonly record struct PersonLikeness(int Person, float Likeness, float Margin);
