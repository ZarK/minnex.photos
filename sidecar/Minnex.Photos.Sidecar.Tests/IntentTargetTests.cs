using Minnex.Photos.Sidecar;

/// <summary>Carrying intent into a merge inside the caller's transaction.</summary>
internal static class IntentTargetTests
{
  public static void Run()
  {
    AMergeCarriesIntentInTheCallersTransaction();
    Console.WriteLine("Intent target tests passed.");
  }

  private static void AMergeCarriesIntentInTheCallersTransaction()
  {
    using var library = new IntentTestLibrary();
    var survivor = library.AddItem();
    var retired = library.AddItem();
    library.Run("setTitle", new { text = "Kept" }, new[] { survivor });
    library.Run("setTitle", new { text = "Newer" }, new[] { retired });
    library.Run("leaveForNow", new { room = "time" }, new[] { retired });

    IReadOnlyList<(IntentKey Key, string Value)> displaced;
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (PipelineSqlite.TakeWriteTurn(library.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    {
      displaced = library.Service.CarryMerge(connection, transaction, survivor, retired);
      transaction.Commit();
    }

    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", survivor)) == "Newer", "The more recent title is carried.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_deferrals WHERE minnex_item_id = $id;", ("$id", survivor)) == 1, "The deferral is carried.");
    Require(displaced.Count == 1 && displaced[0].Key.Field == "title" && displaced[0].Value == "{\"text\":\"Kept\"}", "The displaced title is returned for the identity event.");
    Require(library.Rows("SELECT origin || '|' || action || '|' || surface FROM intent_change_sets WHERE command = 'minnexItems.merge';").SequenceEqual(new[] { "engine|engine.carry|engine" }), "The carried values are one change set with origin engine.");
    Require(library.Targets.HasUserIntent.Contains(survivor), "The surviving minnex item has user intent.");
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
