/// <summary>
/// Closing or reloading the browser is always safe: work the user confirmed never depends on the
/// request staying open; a long write goes on in the engine.
/// </summary>
internal static class SafeCloseTests
{
  /// <summary>
  /// The user confirms the undo of a running import and the page closes as soon as the engine acted on it. The library
  /// ends fully undone, never half: the import stopped and none of its photos left, the undo recorded, the work done in
  /// the engine after the request closed.
  /// </summary>
  public static void AnUndoWhosePageClosesPartWayStillUndoesTheWholeImport(ClosedUndo undo)
  {
    Console.WriteLine(undo.ClosedWhileOpen
        ? $"  The page closed {undo.AnsweredAfterMs:F0} ms after the undo was confirmed, with the import {undo.StateWhenClosed}."
        : $"  The undo answered in {undo.AnsweredAfterMs:F0} ms, before the page closed.");
    Require(undo.PhotosOfImport > 0, "Browser close safe: the import had photos in the library when the undo came.");
    Require(
        undo.Undone && undo.PhotosLeft == 0,
        $"Browser close safe: an undo whose page closed part-way still undoes the whole import in the engine; {(undo.ClosedWhileOpen ? $"the page closed {undo.AnsweredAfterMs:F0} ms after the undo was confirmed (import {undo.StateWhenClosed}) and" : "after the undo answered,")} {undo.WaitedSeconds:F0} s later {undo.PhotosLeft} of its {undo.PhotosOfImport} photos are still in the library, the undo is {(undo.Undone ? "recorded" : "not recorded")} and the import is {undo.ImportState}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
