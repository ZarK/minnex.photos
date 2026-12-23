using System.Runtime.InteropServices;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The start of the engine on a library that an earlier engine did not close: the write-ahead file it left is read
/// once and emptied before the engine listens, and a library this build refuses is not changed.
/// </summary>
internal static partial class DatabaseStartTests
{
  private const int Rows = 256;
  private const int Passes = 32;

  public static void Run()
  {
    AStartReadsALeftWriteAheadFileOnce();
    AStartEmptiesALeftWriteAheadFile();
    ARefusedLibraryKeepsItsFiles();
    AFileThatIsNotADatabaseIsNotEmptied();
    Console.WriteLine("Database start tests passed.");
  }

  private static void AStartReadsALeftWriteAheadFileOnce()
  {
    if (ReadBytes() is null)
    {
      TestGroups.Skip(nameof(AStartReadsALeftWriteAheadFileOnce), "a process read counter (Windows or Linux)");
      return;
    }

    using var folder = new Folder();
    var path = LeftLibrary(folder);
    var wal = PipelineSqlite.WalBytes(path);
    Require(wal >= 32L * 1024 * 1024, $"The library left a write-ahead file of 32 MB; it is {wal:N0} bytes.");
    var before = ReadBytes()!.Value;
    var started = DatabaseBootstrap.Run(path, libraryProblem: null);
    var read = ReadBytes()!.Value - before;
    Require(started.Ready, $"The library opens; got {started.ErrorMessage}.");
    Require(read < 48L * 1024 * 1024, $"The start reads the {wal:N0} bytes of the write-ahead file once; it read {read:N0} bytes.");
  }

  private static void AStartEmptiesALeftWriteAheadFile()
  {
    using var folder = new Folder();
    var path = LeftLibrary(folder);
    var steps = new List<(string Phase, string Label)>();
    using (var log = WalCheckpointTests.ForcedLines.Capture("wal.checkpoint.start"))
    {
      var started = DatabaseBootstrap.Run(path, libraryProblem: null, (phase, label) => steps.Add((phase, label)));
      Require(started.Ready, $"The library opens; got {started.ErrorMessage}.");
      Require(PipelineSqlite.WalBytes(path) == 0, $"The start leaves a write-ahead file of 0 bytes; it is {PipelineSqlite.WalBytes(path):N0}.");
      Require(steps.Any(step => step.Phase == "wal" && step.Label.Contains("database recovery", StringComparison.OrdinalIgnoreCase)),
          $"Opening a library with a 32 MB leftover WAL must emit a 'wal' startup step; got [{string.Join(", ", steps.Select(s => $"{s.Phase}:{s.Label}"))}].");
      Require(log.Lines.Count == 1 && !log.Lines[0]["busy"]!.GetValue<bool>() && log.Lines[0]["walBytesBefore"]!.GetValue<long>() >= 32L * 1024 * 1024, $"One line names the size before and an answer that is not busy; got {log}.");
    }

    var cleanSteps = new List<(string Phase, string Label)>();
    Require(DatabaseBootstrap.Run(path, libraryProblem: null, (phase, label) => cleanSteps.Add((phase, label))).Ready, "A clean library opens.");
    Require(cleanSteps.All(step => step.Phase != "wal"), "A clean library with an empty WAL must not emit a WAL recovery startup step.");

    Require(ReadRows(path) == (Rows, Passes), "Every row written before the copy is read back.");

    var busyPath = LeftLibrary(folder, "busy");
    using var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = busyPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    reader.Open();
    using var read = reader.CreateCommand();
    read.CommandText = "BEGIN; SELECT count(*) FROM probe;";
    read.ExecuteScalar();
    using (var log = WalCheckpointTests.ForcedLines.Capture("wal.checkpoint.start"))
    {
      var started = DatabaseBootstrap.Run(busyPath, libraryProblem: null);
      Require(started.Ready, $"With a read of another connection open, the start succeeds; got {started.ErrorMessage}.");
      Require(log.Lines.Count == 1 && log.Lines[0]["busy"]!.GetValue<bool>(), $"Its line says busy; got {log}.");
    }
  }

  private static void ARefusedLibraryKeepsItsFiles()
  {
    using var folder = new Folder();
    var source = Path.Combine(folder.Root, "source", "library.sqlite");
    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
    var path = Path.Combine(folder.Root, "old", "library.sqlite");
    using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
    {
      writer.Open();
      using var command = writer.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0; CREATE TABLE photos (id INTEGER PRIMARY KEY, bytes BLOB NOT NULL); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 64) INSERT INTO photos (bytes) SELECT randomblob(4000) FROM n;";
      command.ExecuteNonQuery();
      CopyWhileOpen(source, path);
    }

    var files = new[] { path, path + "-wal" };
    Require(new FileInfo(path + "-wal").Length > 0, "The old library has a write-ahead file left.");
    var bytesBefore = files.Select(File.ReadAllBytes).ToArray();
    var timesBefore = files.Select(File.GetLastWriteTimeUtc).ToArray();
    var started = DatabaseBootstrap.Run(path, libraryProblem: null);
    Require(!started.Ready && started.ErrorMessage is { } message && message.Contains("before the v1 schema", StringComparison.Ordinal), $"The start refuses a library from before the v1 schema; got {started.ErrorMessage}.");
    for (var index = 0; index < files.Length; index++)
    {
      Require(File.ReadAllBytes(files[index]).AsSpan().SequenceEqual(bytesBefore[index]), $"The bytes of {Path.GetFileName(files[index])} are the same after the refused start.");
      Require(File.GetLastWriteTimeUtc(files[index]) == timesBefore[index], $"The write time of {Path.GetFileName(files[index])} is the same after the refused start.");
    }
  }

  private static void AFileThatIsNotADatabaseIsNotEmptied()
  {
    using var folder = new Folder();
    var path = Path.Combine(folder.Root, "library.sqlite");
    File.WriteAllBytes(path, Enumerable.Range(0, 8192).Select(index => (byte)('a' + (index % 26))).ToArray());
    File.WriteAllBytes(path + "-wal", Enumerable.Range(0, 32768).Select(index => (byte)(index % 251)).ToArray());
    var files = new[] { path, path + "-wal" };
    var bytesBefore = files.Select(File.ReadAllBytes).ToArray();
    var timesBefore = files.Select(File.GetLastWriteTimeUtc).ToArray();
    using (var log = WalCheckpointTests.ForcedLines.Capture("wal.checkpoint.start"))
    {
      var started = DatabaseBootstrap.Run(path, libraryProblem: null);
      Require(!started.Ready && started.ErrorMessage is { } message && message.Contains("not a database", StringComparison.Ordinal), $"The start refuses a file that is not a database; got {started.ErrorMessage}.");
      Require(log.Lines.Count == 0, $"A refused start writes no line that the write-ahead file was emptied; got {log}.");
    }

    for (var index = 0; index < files.Length; index++)
    {
      Require(File.ReadAllBytes(files[index]).AsSpan().SequenceEqual(bytesBefore[index]), $"The bytes of {Path.GetFileName(files[index])} are the same after the refused start.");
      Require(File.GetLastWriteTimeUtc(files[index]) == timesBefore[index], $"The write time of {Path.GetFileName(files[index])} is the same after the refused start.");
    }
  }

  /// <summary>
  /// An engine library whose database and write-ahead file were copied while a writer connection was open: a library
  /// that was not closed. The write-ahead file holds 32 passes over the same 256 rows, about 32 MB.
  /// </summary>
  private static string LeftLibrary(Folder folder, string name = "left")
  {
    var source = Path.Combine(folder.Root, name + "-source", "library.sqlite");
    Directory.CreateDirectory(Path.GetDirectoryName(source)!);
    Require(DatabaseBootstrap.Run(source, libraryProblem: null).Ready, "A new library opens.");
    var target = Path.Combine(folder.Root, name, "library.sqlite");
    using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
    {
      writer.Open();
      using var command = writer.CreateCommand();
      command.CommandText = "PRAGMA wal_autocheckpoint = 0; CREATE TABLE probe (id INTEGER PRIMARY KEY, bytes BLOB NOT NULL, pass INTEGER NOT NULL);";
      command.ExecuteNonQuery();
      command.CommandText = "INSERT INTO probe (bytes, pass) VALUES (randomblob(4000), 0);";
      for (var row = 0; row < Rows; row++)
      {
        command.ExecuteNonQuery();
      }

      command.CommandText = "UPDATE probe SET bytes = randomblob(4000), pass = pass + 1;";
      for (var pass = 0; pass < Passes; pass++)
      {
        command.ExecuteNonQuery();
      }

      CopyWhileOpen(source, target);
    }

    SqliteConnection.ClearAllPools();
    return target;
  }

  private static (long Rows, long Pass) ReadRows(string path)
  {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*), min(pass) FROM probe;";
    using var reader = command.ExecuteReader();
    reader.Read();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static void CopyWhileOpen(string source, string target)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    foreach (var suffix in new[] { string.Empty, "-wal" })
    {
      using var from = new FileStream(source + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      using var to = new FileStream(target + suffix, FileMode.CreateNew, FileAccess.Write);
      from.CopyTo(to);
    }
  }

  /// <summary>The bytes this process has read from files so far, or null where the system does not count them.</summary>
  private static long? ReadBytes()
  {
    if (OperatingSystem.IsWindows())
    {
      return GetProcessIoCounters(GetCurrentProcess(), out var counters) ? (long)counters.ReadTransferCount : null;
    }

    if (OperatingSystem.IsLinux())
    {
      var line = File.ReadLines("/proc/self/io").FirstOrDefault(text => text.StartsWith("rchar:", StringComparison.Ordinal));
      return line is null ? null : long.Parse(line["rchar:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    return null;
  }

  [LibraryImport("kernel32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static partial bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

  [LibraryImport("kernel32.dll")]
  private static partial IntPtr GetCurrentProcess();

  [StructLayout(LayoutKind.Sequential)]
  private struct IoCounters
  {
    public ulong ReadOperationCount;
    public ulong WriteOperationCount;
    public ulong OtherOperationCount;
    public ulong ReadTransferCount;
    public ulong WriteTransferCount;
    public ulong OtherTransferCount;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class Folder : IDisposable
  {
    public string Root { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "minnex.photos", "database-start", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(Root);
    }
  }
}
