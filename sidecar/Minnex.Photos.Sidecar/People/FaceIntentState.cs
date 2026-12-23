namespace Minnex.Photos.Sidecar.People;

/// <summary>The user's answer about one face.</summary>
public enum FaceAnswer : byte
{
  /// <summary>No answer: the face is named by metadata or automatically, or free.</summary>
  NoAnswer = 0,

  /// <summary>The face is a given person.</summary>
  Person = 1,

  /// <summary>Nobody the user names here (taken away from a person): free again, never named automatically.</summary>
  Nobody = 2,

  NotAFace = 3,

  /// <summary>Someone the user does not know: never asked about, and faces like it are set aside too.</summary>
  SetAside = 4,
}

/// <summary>
/// The face intent learning reads: answers, "ask again" marks, rejected persons per face, pairs kept apart and the
/// automatic naming setting. Person numbers are resolved through merges by the caller.
/// </summary>
public sealed class FaceIntentState
{
  private readonly Dictionary<int, HashSet<int>> rejections = [];
  private readonly Dictionary<int, HashSet<int>> keptApart = [];

  public FaceIntentState(int faceCount)
  {
    Answer = new FaceAnswer[faceCount];
    AnswerPerson = new int[faceCount];
    Array.Fill(AnswerPerson, -1);
    AskAgain = new bool[faceCount];
  }

  public FaceAnswer[] Answer { get; }

  public int[] AnswerPerson { get; }

  /// <summary>Asked about again: never set aside automatically for looking like a set-aside face.</summary>
  public bool[] AskAgain { get; }

  public bool AutomaticNaming { get; set; } = true;

  /// <summary>The number of faces the user set aside; look-alike setting aside runs only when there is one.</summary>
  public int SetAsideCount { get; private set; }

  public void SetAnswer(int face, FaceAnswer answer, int person = -1)
  {
    if (answer == FaceAnswer.Person && person < 0)
    {
      throw new ArgumentException("A person answer needs a person.", nameof(person));
    }

    if (Answer[face] == FaceAnswer.SetAside)
    {
      SetAsideCount--;
    }

    if (answer == FaceAnswer.SetAside)
    {
      SetAsideCount++;
    }

    Answer[face] = answer;
    AnswerPerson[face] = answer == FaceAnswer.Person ? person : -1;
  }

  public void Reject(int face, int person) => Add(rejections, face, person);

  public void RemoveRejection(int face, int person)
  {
    if (rejections.TryGetValue(face, out var set) && set.Remove(person) && set.Count == 0)
    {
      rejections.Remove(face);
    }
  }

  public bool IsRejected(int face, int person) => rejections.TryGetValue(face, out var set) && set.Contains(person);

  /// <summary>Kept apart is stored both ways.</summary>
  public void KeepApart(int a, int b)
  {
    if (a == b)
    {
      return;
    }

    // A regrouping on another thread may be taking its snapshot.
    lock (keptApart)
    {
      Add(keptApart, a, b);
      Add(keptApart, b, a);
    }
  }

  /// <summary>Takes back a pair kept apart, both ways.</summary>
  public void RemoveKeptApart(int a, int b)
  {
    lock (keptApart)
    {
      Remove(keptApart, a, b);
      Remove(keptApart, b, a);
    }
  }

  public bool AreKeptApart(int a, int b) => keptApart.TryGetValue(a, out var set) && set.Contains(b);

  public bool HasKeptApart(int face) => keptApart.ContainsKey(face);

  /// <summary>A copy of the pairs kept apart, for work that runs while new answers arrive.</summary>
  public KeptApartPairs SnapshotKeptApart()
  {
    lock (keptApart)
    {
      return new(keptApart.ToDictionary(entry => entry.Key, entry => (IReadOnlySet<int>)entry.Value.ToHashSet()));
    }
  }

  private static void Remove(Dictionary<int, HashSet<int>> map, int key, int value)
  {
    if (map.TryGetValue(key, out var set) && set.Remove(value) && set.Count == 0)
    {
      map.Remove(key);
    }
  }

  private static void Add(Dictionary<int, HashSet<int>> map, int key, int value)
  {
    if (!map.TryGetValue(key, out var set))
    {
      set = [];
      map[key] = set;
    }

    set.Add(value);
  }
}

/// <summary>Pairs of faces the user said are not the same person, stored both ways.</summary>
public sealed class KeptApartPairs
{
  private readonly Dictionary<int, IReadOnlySet<int>> pairs;

  internal KeptApartPairs(Dictionary<int, IReadOnlySet<int>> pairs)
  {
    this.pairs = pairs;
  }

  public bool AreKeptApart(int a, int b) => pairs.TryGetValue(a, out var set) && set.Contains(b);

  public bool HasKeptApart(int face) => pairs.ContainsKey(face);
}
