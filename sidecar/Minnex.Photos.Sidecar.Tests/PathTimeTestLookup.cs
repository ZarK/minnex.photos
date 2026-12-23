using Minnex.Photos.Sidecar;

/// <summary>
/// Path date checks for tests: the group states, folder series and camera proofs a test sets, and
/// the unchecked answers otherwise.
/// </summary>
internal sealed class PathTimeTestLookup : IPathTimeLookup
{
  private readonly Dictionary<string, PathTimeUnit> units = new(StringComparer.Ordinal);

  /// <summary>The series every folder has; null for none.</summary>
  public SeriesCheck? AnySeries { get; init; }

  /// <summary>The proven cameras.</summary>
  public HashSet<string> ProvenCameras { get; } = new(StringComparer.Ordinal);

  /// <summary>Checks where every folder holds a series of times with the given number of shots.</summary>
  public static PathTimeTestLookup SeriesOf(int shots) => new() { AnySeries = new SeriesCheck(shots, 0, null) };

  /// <summary>Sets the state of a group.</summary>
  public PathTimeTestLookup With(string unitKey, PathTimeCounts counts, string day = PathTimeVerdicts.Unverified, string token = PathTimeVerdicts.Unverified, string name = PathTimeVerdicts.Unverified)
  {
    units[unitKey] = new PathTimeUnit(unitKey, counts, day, token, name);
    return this;
  }

  public PathTimeUnit Unit(string unitKey) => units.TryGetValue(unitKey, out var unit) ? unit : PathTimeUnit.None(unitKey);

  public SeriesCheck Series(string sourceFolderId, string folderKey, DateOnly? folderDay) => AnySeries ?? new SeriesCheck(0, 0, SeriesCheck.Few);

  public bool CameraProven(string cameraKey) => ProvenCameras.Contains(cameraKey);
}
