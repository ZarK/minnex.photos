/// <summary>
/// Test media that the public corpus does not have, from a file a developer names on their own computer. A test that
/// needs one is skipped when it is not set.
/// </summary>
internal static class LocalTestMedia
{
  /// <summary>
  /// An iPhone HEIC: a 4032x3024 grid of 512 px HEVC tiles, rotated 90 degrees (irot), with a Display P3 profile and a
  /// 320x240 thumbnail item at ffmpeg stream 0:48.
  /// </summary>
  public const string HeicGridEnvironmentName = "MINNEX_TEST_HEIC_GRID";

  /// <summary>The iPhone HEIC this computer names, or null when there is none.</summary>
  public static string? HeicGrid(string test)
  {
    var path = Environment.GetEnvironmentVariable(HeicGridEnvironmentName);
    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
    {
      return path;
    }

    TestGroups.Skip(test, $"an iPhone HEIC tile grid ({HeicGridEnvironmentName})");
    return null;
  }
}
