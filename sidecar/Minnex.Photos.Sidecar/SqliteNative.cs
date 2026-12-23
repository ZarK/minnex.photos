using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What a connection to the library database holds at one moment.</summary>
internal enum LibraryTransaction
{
  /// <summary>No transaction: the connection holds no state of the database.</summary>
  None,

  /// <summary>A read transaction: the connection reads one state of the database until it ends.</summary>
  Read,

  /// <summary>A write transaction.</summary>
  Write,

  /// <summary>Another thread runs a statement on the connection now, so it reads or writes.</summary>
  Statement,
}

/// <summary>
/// The calls into the SQLite library that its managed binding does not offer: what transaction a connection holds, asked
/// from another thread without waiting for it, and a flush of the database file through the connection's own file.
/// </summary>
internal static unsafe class SqliteNative
{
  private const string Library = "e_sqlite3";
  private const int FileControlFilePointer = 7;
  private const int SyncNormal = 2;

  /// <summary>The slot of <c>xSync</c> in <c>sqlite3_io_methods</c>: after <c>iVersion</c>, <c>xClose</c>, <c>xRead</c>, <c>xWrite</c> and <c>xTruncate</c>.</summary>
  private const int SyncSlot = 5;

  /// <summary>
  /// What transaction the connection holds on the library database now. It is safe from any thread while the connection
  /// is used on another: it only tries the connection's own lock, never waits for it, and answers
  /// <see cref="LibraryTransaction.Statement"/> when a statement holds that lock. A connection that is closed, or one
  /// SQLite does not lock for use from several threads, answers <see cref="LibraryTransaction.None"/>.
  /// </summary>
  public static LibraryTransaction TransactionOf(SqliteConnection connection)
  {
    var handle = connection.Handle;
    if (handle is null || handle.IsInvalid)
    {
      return LibraryTransaction.None;
    }

    var kept = false;
    try
    {
      // The handle stays open until it is released here, also when the connection closes meanwhile.
      handle.DangerousAddRef(ref kept);
      var database = handle.DangerousGetHandle();
      var mutex = sqlite3_db_mutex(database);
      if (mutex == IntPtr.Zero)
      {
        return LibraryTransaction.None;
      }

      if (sqlite3_mutex_try(mutex) != SQLitePCL.raw.SQLITE_OK)
      {
        return LibraryTransaction.Statement;
      }

      try
      {
        fixed (byte* main = "main"u8)
        {
          return sqlite3_txn_state(database, main) switch
          {
            1 => LibraryTransaction.Read,
            2 => LibraryTransaction.Write,
            _ => LibraryTransaction.None,
          };
        }
      }
      finally
      {
        sqlite3_mutex_leave(mutex);
      }
    }
    catch (ObjectDisposedException)
    {
      return LibraryTransaction.None;
    }
    finally
    {
      if (kept)
      {
        handle.DangerousRelease();
      }
    }
  }

  /// <summary>
  /// Flushes the database file to the disk through the file that the connection has open, as SQLite does at the end of
  /// a checkpoint that copied every page. Only the thread that uses the connection calls it. False when SQLite gave no
  /// file or the flush failed.
  /// </summary>
  public static bool FlushDatabaseFile(SqliteConnection connection)
  {
    var handle = connection.Handle;
    if (handle is null || handle.IsInvalid)
    {
      return false;
    }

    IntPtr file = IntPtr.Zero;
    fixed (byte* main = "main"u8)
    {
      if (sqlite3_file_control(handle.DangerousGetHandle(), main, FileControlFilePointer, &file) != SQLitePCL.raw.SQLITE_OK || file == IntPtr.Zero)
      {
        return false;
      }
    }

    // A sqlite3_file starts with the pointer to its sqlite3_io_methods; it is null for a file that is not open.
    var methods = *(IntPtr*)file;
    if (methods == IntPtr.Zero)
    {
      return false;
    }

    var sync = (delegate* unmanaged[Cdecl]<IntPtr, int, int>)((IntPtr*)methods)[SyncSlot];
    return sync(file, SyncNormal) == SQLitePCL.raw.SQLITE_OK;
  }

  [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
  private static extern IntPtr sqlite3_db_mutex(IntPtr database);

  [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
  private static extern int sqlite3_mutex_try(IntPtr mutex);

  [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
  private static extern void sqlite3_mutex_leave(IntPtr mutex);

  [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
  private static extern int sqlite3_txn_state(IntPtr database, byte* schema);

  [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
  private static extern int sqlite3_file_control(IntPtr database, byte* schema, int operation, void* argument);
}
