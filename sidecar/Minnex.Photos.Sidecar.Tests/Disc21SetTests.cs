/// <summary>
/// The DISC21 reader on a made-up set in a scratch folder: plain ids load with and without the header line, and an id
/// that is not a plain file name (a path into another folder, a rooted path, a parent step) is refused before any file
/// outside the queries and references folders is opened, with a message that names no id.
/// </summary>
internal static class Disc21SetTests
{
  public static void Run()
  {
    var folder = Path.Combine(Path.GetTempPath(), "minnex-disc21-" + Guid.NewGuid().ToString("N"));
    var root = Path.Combine(folder, "set");
    Directory.CreateDirectory(Path.Combine(root, "queries"));
    Directory.CreateDirectory(Path.Combine(root, "references"));
    try
    {
      foreach (var name in new[] { "queries/Q1.jpg", "queries/Q2.jpg", "references/R1.jpg", "references/R2.jpg", "references/R3.jpg" })
      {
        File.WriteAllBytes(Path.Combine(root, name), Array.Empty<byte>());
      }

      // Files outside the set that an id with a path would reach.
      File.WriteAllBytes(Path.Combine(folder, "outside.jpg"), Array.Empty<byte>());
      var rooted = Path.Combine(folder, "rooted");

      LoadsPlainIds(root);
      foreach (var (change, csv) in new[]
      {
        ("a query id with a parent step", "../../outside,R1"),
        ("a reference id with a parent step", "Q1,../../outside"),
        ("a rooted query id", $"{rooted},R1"),
        ("a rooted reference id", $"Q1,{rooted}"),
        ("a query id in a sub-folder", "sub/Q1,R1"),
        ("a reference id in a sub-folder", "Q1,sub\\R1"),
        ("a query id that is a parent step", "..,R1"),
      })
      {
        File.WriteAllBytes(rooted + ".jpg", Array.Empty<byte>());
        File.WriteAllText(Path.Combine(root, "ground_truth.csv"), "Q2,R2\n" + csv + "\n");
        RefusesId(root, change, csv);
      }
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }

    Console.WriteLine("DISC21 set tests passed.");
  }

  private static void LoadsPlainIds(string root)
  {
    foreach (var header in new[] { string.Empty, "query_id,reference_id\n" })
    {
      File.WriteAllText(Path.Combine(root, "ground_truth.csv"), header + "Q1,R3\nQ2,\n");
      var set = Disc21Set.Load(root);
      Require(set.QueryPaths.Count == 2 && set.ReferencePaths.Count == 3, "A plain DISC21 set must load two queries and three references.");
      Require(set.ReferencePaths[set.Truth[0]] == Path.Combine(root, "references", "R3.jpg") && set.Truth[1] == -1, "A plain DISC21 set must pair Q1 with R3 and Q2 with none.");
    }
  }

  private static void RefusesId(string root, string change, string csv)
  {
    try
    {
      Disc21Set.Load(root);
    }
    catch (InvalidOperationException ex)
    {
      Require(ex.Message == Disc21Set.IdMessage, $"The DISC21 reader must refuse {change} as an id that is not a plain file name.");
      foreach (var part in csv.Split(','))
      {
        Require(!ex.Message.Contains(part, StringComparison.Ordinal), $"The refusal of {change} must name no id.");
      }

      return;
    }

    throw new InvalidOperationException($"The DISC21 reader must refuse {change}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
