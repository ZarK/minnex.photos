namespace Minnex.Photos.Sidecar;

/// <summary>
/// Minnex items and file copies as the library identity tables hold them: <c>minnex_items</c>,
/// <c>file_copies</c> and <c>minnex_item_aliases</c>, whose writer collapses alias chains.
/// </summary>
internal sealed class LibraryIdentityIntentTargets : IIntentTargets
{
  public IntentMinnexItem? FindMinnexItem(IntentSqlContext ctx, string id)
  {
    var command = ctx.Command("""
        SELECT id, canonical_file_copy_id FROM minnex_items
        WHERE id = COALESCE((SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id), $id) AND state = 'active';
        """);
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    return reader.Read() ? new IntentMinnexItem(reader.GetString(0), reader.GetString(1)) : null;
  }

  public IntentFileCopy? FindFileCopy(IntentSqlContext ctx, string id)
  {
    var command = ctx.Command("SELECT id, minnex_item_id, relative_path FROM file_copies WHERE id = $id;");
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    return reader.Read() ? new IntentFileCopy(reader.GetString(0), reader.GetString(1), FileName(reader.GetString(2))) : null;
  }

  public IReadOnlyList<IntentFileCopy> FileCopiesOf(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("SELECT id, minnex_item_id, relative_path FROM file_copies WHERE minnex_item_id = $id ORDER BY id;");
    command.Parameters.AddWithValue("$id", minnexItemId);
    var copies = new List<IntentFileCopy>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      copies.Add(new IntentFileCopy(reader.GetString(0), reader.GetString(1), FileName(reader.GetString(2))));
    }

    return copies;
  }

  /// <summary>Sets the flag; it is never cleared automatically (library identity 4.6).</summary>
  public void MarkHasUserIntent(IntentSqlContext ctx, IReadOnlyCollection<string> minnexItemIds)
  {
    foreach (var id in minnexItemIds)
    {
      var command = ctx.Command("UPDATE minnex_items SET has_user_intent = 1 WHERE id = $id AND has_user_intent = 0;");
      command.Parameters.AddWithValue("$id", id);
      command.ExecuteNonQuery();
    }
  }

  private static string FileName(string relativePath) => PathKeys.Split(relativePath).Name;
}
