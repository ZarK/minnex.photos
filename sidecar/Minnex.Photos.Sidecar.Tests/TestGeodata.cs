using Minnex.Photos.Sidecar;

/// <summary>The geodata of a test: one folder that stands for all the packs, as the real data folders do too.</summary>
internal static class TestGeodata
{
  public static GeodataFolders AllIn(string root) => new(
      Path.Combine(root, "addresses"),
      Path.Combine(root, "names"),
      Path.Combine(root, "trails"),
      root,
      root,
      new[] { root },
      root);
}
