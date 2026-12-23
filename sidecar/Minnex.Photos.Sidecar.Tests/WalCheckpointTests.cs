using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The write-ahead file of the library database while the pipeline writes: a forced checkpoint starts it over though
/// reads overlap, never beside a PASSIVE checkpoint, fails no write while a read is held, and stops its copy at its time
/// limit; a stop empties it. The databases are made up and at most 64 MB; the sizes and times are small ones.
/// </summary>
internal static class WalCheckpointTests
{
  private const int PageBytes = 4096;

  /// <summary>A large file of 1 MB and gaps of milliseconds, so no test waits for the engine's own times.</summary>
  private static readonly ForcedCheckpointLimits Small = ForcedCheckpointLimits.Default with
  {
    LargeBytes = 1024 * 1024,
    Gap = TimeSpan.FromMilliseconds(50),
    LongestGap = TimeSpan.FromMilliseconds(400),
  };

  public static void Run()
  {
    OverlappingReadsDoNotKeepTheWriteAheadFileFromStartingOver();
    AForcedCheckpointNeverRunsBesideAPassiveOne();
    AHeldReadFailsTheForcedCheckpointAndNoWrite();
    AFailedForcedCheckpointNamesTheConnectionsInsideATransaction();
    AForcedCheckpointCopiesBeforeItTakesTheWriteTurn();
    AReadThatHoldsMuchBackFailsTheForcedCheckpointOutsideTheWriteTurn();
    TheTimesOfAForcedCheckpointKeepItsHoldUnderFourSeconds();
    AForcedCheckpointStopsItsCopyAtTheTimeLimit();
    AStopEmptiesTheWriteAheadFile();
    Tier2DrainsSlowOverlappingReadersAndResetsTheWriteAheadFile();
    AboveEmergencyCeilingRetryGapStaysCappedAtEmergencyGap();
    InteractiveRequestsCompleteImmediatelyDuringTier2ReaderDrain();
    OpenReadMultiStatementConnectionNeverSelfDeadlocksDuringTier2Drain();
    Tier2DrainTimeoutAboveTurnCopyBudgetTakesNoWriteTurnAndBacksOffExponentially();
    ConnectionPragmasAndOptimizeAreActive();
    LibraryFeedMultiChunkBuildOpensShortConnectionPerChunk();
    BackgroundScopeResetsInteractiveRequestInsideTaskRun();
    Tier2EmergencyRecoversPromptlyAfterPinningReaderCloses();
    Console.WriteLine("Write-ahead file checkpoint tests passed.");
  }

  private static void OverlappingReadsDoNotKeepTheWriteAheadFileFromStartingOver()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    using (var readers = new OverlappingReaders(library.Path, count: 3, holdMilliseconds: 60))
    {
      using var writer = PipelineSqlite.OpenWriter(library.Path);
      // 40 MB at about 20 MB per second, in transactions of 100 pages.
      WriteMegabytes(writer, library.Path, Small, megabytes: 40, pagesPerTransaction: 100, megabytesPerSecond: 20);
      log.WaitForTriesToEnd(library.Path);
      var wal = PipelineSqlite.WalBytes(library.Path);
      Require(readers.Running, "The readers still read.");
      Require(wal < 8L * 1024 * 1024, $"While reads overlap, the write-ahead file is started over instead of holding the 40 MB written; it is {wal:N0} bytes.");
      Require(log.Lines.Any(line => line["emptied"]!.GetValue<bool>()), $"At least one forced checkpoint emptied the file; lines: {log}.");
    }
  }

  private static void AForcedCheckpointNeverRunsBesideAPassiveOne()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    using (new OverlappingReaders(library.Path, count: 3, holdMilliseconds: 60))
    {
      // Writers that never rest, with more than 1,000 pages per transaction: each runs a PASSIVE checkpoint after each
      // of its commits, while the other writes, so a forced checkpoint is often due while a PASSIVE one runs.
      var writers = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
      {
        using var writer = PipelineSqlite.OpenWriter(library.Path);
        WriteMegabytes(writer, library.Path, Small, megabytes: 32, pagesPerTransaction: 1_100, megabytesPerSecond: null);
      })).ToList();
      // A write connection that does not count its commits checkpoints by itself, at any time: here without a pause,
      // so a forced checkpoint often meets a checkpoint that holds the checkpoint lock.
      var writing = true;
      var automatic = new Thread(() =>
      {
        using var connection = PipelineSqlite.OpenReadWrite(library.Path);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        while (Volatile.Read(ref writing))
        {
          command.ExecuteNonQuery();
          Thread.Yield();
        }
      });
      automatic.Start();
      writers.ForEach(writer => writer.Start());
      writers.ForEach(writer => writer.Join());
      Volatile.Write(ref writing, false);
      automatic.Join();
      log.WaitForTriesToEnd(library.Path);
    }

    Require(log.Lines.Count > 0, "The writer started forced checkpoints.");
    foreach (var line in log.Lines)
    {
      var answers = line["answers"]!.AsArray();
      Require(line["emptied"]!.GetValue<bool>(), $"Every forced checkpoint empties the file; got {line.ToJsonString()}.");
      var last = answers[^1]!.AsArray();
      Require(!(last[0]!.GetValue<long>() == 1 && last[1]!.GetValue<long>() == -1), $"No forced checkpoint ends on a call that did not wait; got {line.ToJsonString()}.");
      Require(answers.Count(answer => answer!.AsArray()[1]!.GetValue<long>() >= 0) <= 3, $"A forced checkpoint makes three waiting calls at most; got {line.ToJsonString()}.");
    }
  }

  private static void AHeldReadFailsTheForcedCheckpointAndNoWrite()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      Gap = TimeSpan.FromMilliseconds(150),
      LongestGap = TimeSpan.FromMilliseconds(1_200),
      BusyTimeout = TimeSpan.FromMilliseconds(100),
    };
    // A connection that is open and reads nothing holds no state of the database.
    var idleLine = LineHere() + 1;
    using var idle = PipelineSqlite.OpenRead(library.Path);
    var readerLine = LineHere() + 1;
    var reader = PipelineSqlite.OpenRead(library.Path);
    var snapshot = PipelineSqlite.ReadSnapshot(reader);
    using var heldRead = new Ending(() =>
    {
      snapshot.Dispose();
      reader.Dispose();
    });
    ReadOneRow(reader);
    using var writer = PipelineSqlite.OpenWriter(library.Path);
    void Write() => WriteMegabytes(writer, library.Path, limits, megabytes: 1, pagesPerTransaction: 64, megabytesPerSecond: 10);
    log.WaitForLines(2, TimeSpan.FromSeconds(30), Write);
    log.WaitForTriesToEnd(library.Path);
    Require(log.Lines.Count >= 2, $"The writer started forced checkpoints; lines: {log}.");
    var first = log.Lines[0];
    var second = log.Lines[1];
    Require(!first["emptied"]!.GetValue<bool>() && !second["emptied"]!.GetValue<bool>(), $"A held read keeps the forced checkpoint from emptying the file; lines: {log}.");
    Require(first["answers"]!.AsArray().Count <= 3, $"A forced checkpoint makes three waiting calls at most; got {first.ToJsonString()}.");
    var held = first["connections"]?.AsArray().Select(node => node!.AsObject())
        .FirstOrDefault(connection => connection["file"]!.GetValue<string>() == "WalCheckpointTests.cs" && connection["line"]!.GetValue<int>() == readerLine);
    Require(held is not null && held["mode"]!.GetValue<string>() == "read" && held["seconds"]!.GetValue<double>() >= 0 && held["state"]!.GetValue<string>() == "read",
        $"The failed try names the connection that holds the read with its file, line, mode and age; got {first.ToJsonString()}.");
    var samples = first["samples"]!.GetValue<int>();
    Require(samples >= 1 && held!["inTransaction"]!.GetValue<int>() == samples, $"The held read was inside its transaction at each of the {samples} busy answers; got {first.ToJsonString()}.");
    Require(first["connections"]!.AsArray().Count == 1, $"The idle connection of line {idleLine} and the writer hold no transaction and are not named; got {first.ToJsonString()}.");
    var started = log.Starts;
    Require(started[1] - started[0] >= limits.Gap * 2 - TimeSpan.FromMilliseconds(30), $"After a failed try the next is not due before twice the gap; it started {(started[1] - started[0]).TotalMilliseconds} ms later.");
    log.WaitForLines(3, TimeSpan.FromSeconds(30), Write);
    log.WaitForTriesToEnd(library.Path);
    started = log.Starts;
    Require(started[2] - started[1] >= limits.Gap * 4 - TimeSpan.FromMilliseconds(30), $"After two failed tries the next is not due before four times the gap; it started {(started[2] - started[1]).TotalMilliseconds} ms later.");
    Require(PipelineSqlite.ForcedCheckpointGap(library.Path) == limits.Gap * 8, $"The gap doubled after each failed try; it is {PipelineSqlite.ForcedCheckpointGap(library.Path)}.");

    heldRead.Dispose();
    var before = log.Lines.Count;
    log.WaitForLines(before + 1, TimeSpan.FromSeconds(30), Write);
    log.WaitForTriesToEnd(library.Path);
    Require(log.Lines[before]["emptied"]!.GetValue<bool>(), $"Once the read ended, the next forced checkpoint empties the file; got {log.Lines[before].ToJsonString()}.");
    Require(PipelineSqlite.ForcedCheckpointGap(library.Path) == limits.Gap, $"After a try that emptied the file the gap is the first gap again; it is {PipelineSqlite.ForcedCheckpointGap(library.Path)}.");
    // Every write above ran through the write turn while the forced checkpoints ran; none threw.
    Require(Count(writer) > 1_000, "Every commit of the writer succeeded.");
  }

  private static void AFailedForcedCheckpointNamesTheConnectionsInsideATransaction()
  {
    var limits = Small with { BusyTimeout = TimeSpan.FromMilliseconds(100) };
    using (var library = new TestLibrary())
    using (var log = ForcedLines.Capture())
    {
      using var idle = PipelineSqlite.OpenRead(library.Path);
      using var writer = PipelineSqlite.OpenWriter(library.Path);
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 1, pagesPerTransaction: 64, megabytesPerSecond: null);
      // A statement that gave its first row and was not read to its end holds a read, with no BEGIN.
      var readerLine = LineHere() + 1;
      using var reader = PipelineSqlite.OpenRead(library.Path);
      using var command = reader.CreateCommand();
      command.CommandText = "SELECT id FROM probe ORDER BY id;";
      using (var rows = command.ExecuteReader())
      {
        Require(rows.Read(), "The statement gave its first row.");
        log.WaitForLines(1, TimeSpan.FromSeconds(30), () => WriteMegabytes(writer, library.Path, limits, megabytes: 1, pagesPerTransaction: 64, megabytesPerSecond: 10));
        log.WaitForTriesToEnd(library.Path);
      }

      var line = log.Lines[0];
      var named = line["connections"]?.AsArray().Select(node => node!.AsObject()).ToList() ?? new List<JsonObject>();
      Require(!line["emptied"]!.GetValue<bool>() && named.Count == 1
          && named[0]["file"]!.GetValue<string>() == "WalCheckpointTests.cs" && named[0]["line"]!.GetValue<int>() == readerLine && named[0]["state"]!.GetValue<string>() == "read",
          $"The failed try names the one connection with a statement in progress; got {line.ToJsonString()}.");
      Require(named[0]["statement"]!.GetValue<string>() == "SELECT id FROM probe ORDER BY id;" && named[0]["statementSeconds"]!.GetValue<double>() > 0,
          $"It gives the statement that the connection started last and the seconds since; got {line.ToJsonString()}.");
    }

    using (var library = new TestLibrary())
    using (var log = ForcedLines.Capture())
    {
      using var idle = PipelineSqlite.OpenRead(library.Path);
      using var writer = PipelineSqlite.OpenWriter(library.Path);
      // A read from outside the engine: no connection of the engine holds it.
      using var outside = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = library.Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
      outside.Open();
      using (outside.BeginTransaction(deferred: true))
      {
        ReadOneRow(outside);
        log.WaitForLines(1, TimeSpan.FromSeconds(30), () => WriteMegabytes(writer, library.Path, limits, megabytes: 1, pagesPerTransaction: 64, megabytesPerSecond: 10));
        log.WaitForTriesToEnd(library.Path);
      }

      var line = log.Lines[0];
      Require(!line["emptied"]!.GetValue<bool>() && line["connections"] is null && line["note"]?.GetValue<string>() == "no tracked connection is in a transaction",
          $"When no connection of the engine holds the read, the failed try says so; got {line.ToJsonString()}.");
    }
  }

  private static void AForcedCheckpointCopiesBeforeItTakesTheWriteTurn()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with { Gap = TimeSpan.FromMilliseconds(1), TurnCopyBytes = 1024 * 1024, CopyPause = TimeSpan.FromMilliseconds(200) };
    using var writer = PipelineSqlite.OpenWriter(library.Path);
    using var reader = PipelineSqlite.OpenRead(library.Path);
    var snapshot = PipelineSqlite.ReadSnapshot(reader);
    ReadOneRow(reader);
    WriteMegabytes(writer, library.Path, limits: null, megabytes: 16, pagesPerTransaction: 256, megabytesPerSecond: null);
    var databaseBytes = new FileInfo(library.Path).Length;
    using (PipelineSqlite.TakeWriteTurn(library.Path))
    {
      // The writer's PASSIVE checkpoint copies nothing past the read; the forced try starts and cannot have the turn.
      PipelineSqlite.CheckpointIfDue(writer, library.Path, limits);
      snapshot.Dispose();
      var clock = Stopwatch.StartNew();
      while (new FileInfo(library.Path).Length < databaseBytes + 16L * 1024 * 1024 && clock.Elapsed < TimeSpan.FromSeconds(10))
      {
        Thread.Sleep(20);
      }

      Require(new FileInfo(library.Path).Length >= databaseBytes + 16L * 1024 * 1024,
          $"The forced checkpoint copies the 16 MB to the database file before it has the write turn; the file grew {new FileInfo(library.Path).Length - databaseBytes:N0} bytes.");
      Require(log.Lines.Count == 0, "The forced checkpoint waits for the write turn.");
    }

    log.WaitForTriesToEnd(library.Path);
    Require(log.Lines.Count == 1 && log.Lines[0]["emptied"]!.GetValue<bool>() && log.Lines[0]["walBytesAfter"]!.GetValue<long>() == 0, $"With the turn it empties the file; lines: {log}.");
    var before = log.Lines[0]["beforeTurn"]!.AsArray();
    var last = before[^1]!.AsArray();
    Require(before.Count is >= 1 and <= 3 && last[1]!.GetValue<long>() == last[2]!.GetValue<long>() && last[1]!.GetValue<long>() >= 4_000,
        $"Its line gives the copies before the turn, the last with every page copied; got {log.Lines[0].ToJsonString()}.");
    Require(log.Lines[0]["flushFailed"] is null, $"The flush before the turn succeeded, so the line does not say that it failed; got {log.Lines[0].ToJsonString()}.");
    var inTurn = log.Lines[0]["answers"]!.AsArray();
    Require(inTurn.Count == 1 && inTurn[0]!.AsArray()[0]!.GetValue<long>() == 0, $"In the turn one call was left to make; got {log.Lines[0].ToJsonString()}.");
  }

  private static void AReadThatHoldsMuchBackFailsTheForcedCheckpointOutsideTheWriteTurn()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with { Gap = TimeSpan.FromMilliseconds(1), TurnCopyBytes = 1024 * 1024, CopyPause = TimeSpan.FromMilliseconds(20) };
    using var writer = PipelineSqlite.OpenWriter(library.Path);
    var readerLine = LineHere() + 1;
    using var reader = PipelineSqlite.OpenRead(library.Path);
    using (PipelineSqlite.ReadSnapshot(reader))
    {
      ReadOneRow(reader);
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 16, pagesPerTransaction: 256, megabytesPerSecond: null);
      using (PipelineSqlite.TakeWriteTurn(library.Path))
      {
        // The test has the write turn to the end of the try: a try that needed the turn would not end.
        PipelineSqlite.CheckpointIfDue(writer, library.Path, limits);
        var clock = Stopwatch.StartNew();
        while (log.Lines.Count == 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
          Thread.Sleep(20);
        }

        Require(log.Lines.Count == 1, "While a read holds back more than may be copied in the write turn, the forced checkpoint ends without the turn.");
      }
    }

    var line = log.Lines[0];
    Require(!line["emptied"]!.GetValue<bool>() && line["heldMilliseconds"]!.GetValue<long>() == 0 && line["answers"]!.AsArray().Count == 0,
        $"The try failed and held the write turn for no time; got {line.ToJsonString()}.");
    Require(line["beforeTurn"]!.AsArray().Count == 3 && line["samples"]!.GetValue<int>() == 3, $"It copied three times before it gave up; got {line.ToJsonString()}.");
    var named = line["connections"]!.AsArray().Select(node => node!.AsObject()).ToList();
    Require(named.Count == 1 && named[0]["line"]!.GetValue<int>() == readerLine && named[0]["inTransaction"]!.GetValue<int>() == 3,
        $"It names the connection that held the read at each of the three copies; got {line.ToJsonString()}.");
    WriteMegabytes(writer, library.Path, Small, megabytes: 2, pagesPerTransaction: 1_300, megabytesPerSecond: null);
    log.WaitForTriesToEnd(library.Path);
    Require(log.Lines.Count >= 2 && log.Lines[^1]["emptied"]!.GetValue<bool>(), $"Once the read ended, a forced checkpoint empties the file; lines: {log}.");
  }

  /// <summary>
  /// In the write turn a forced checkpoint can last to its interrupt, then flush what that call copied and wait once more
  /// for readers. The copy before the turn leaves at most <see cref="ForcedCheckpointLimits.TurnCopyBytes"/> for that
  /// flush; a flush of 392 MB was measured at 2.3 s, so a second is a wide allowance for it.
  /// </summary>
  private static void TheTimesOfAForcedCheckpointKeepItsHoldUnderFourSeconds()
  {
    var limits = ForcedCheckpointLimits.Default;
    var longest = limits.Interrupt + limits.BusyTimeout + TimeSpan.FromSeconds(1);
    Require(longest < TimeSpan.FromSeconds(4.5) && limits.Interrupt + limits.BusyTimeout <= TimeSpan.FromSeconds(3.2),
        $"The interrupt and one wait for readers leave a second for the flush before four seconds; they take {(limits.Interrupt + limits.BusyTimeout).TotalSeconds} s.");
    Require(limits.LastCallStart < limits.Interrupt, "No call starts after the interrupt.");
    Require(limits.TurnCopyBytes <= 32L * 1024 * 1024, "At most 32 MB are left to copy in the write turn.");
    Require(limits.DrainTimeout == TimeSpan.FromSeconds(2), $"Default DrainTimeout must be 2 seconds; got {limits.DrainTimeout}.");
    Require(
        TimeSpan.FromTicks(limits.BusyTimeout.Ticks * PipelineSqlite.ForcedWaitingCalls) <= limits.LastCallStart,
        $"ForcedWaitingCalls ({PipelineSqlite.ForcedWaitingCalls}) * BusyTimeout ({limits.BusyTimeout}) must stay <= LastCallStart ({limits.LastCallStart}) so RestartWal fallback is reachable.");
  }

  private static void AForcedCheckpointStopsItsCopyAtTheTimeLimit()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with { Gap = TimeSpan.FromMilliseconds(1), Interrupt = TimeSpan.Zero };
    using var writer = PipelineSqlite.OpenWriter(library.Path);
    using (var reader = PipelineSqlite.OpenRead(library.Path))
    {
      var snapshot = PipelineSqlite.ReadSnapshot(reader);
      ReadOneRow(reader);
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 16, pagesPerTransaction: 256, megabytesPerSecond: null);
      var turn = PipelineSqlite.TakeWriteTurn(library.Path);
      // The PASSIVE checkpoint copies nothing past the read; the forced try waits for the turn.
      PipelineSqlite.CheckpointIfDue(writer, library.Path, limits);
      Thread.Sleep(200);
      snapshot.Dispose();
      var waitingWrite = new Thread(() =>
      {
        using var connection = PipelineSqlite.OpenWriter(library.Path);
        WriteMegabytes(connection, library.Path, ForcedCheckpointLimits.Default, megabytes: 5, pagesPerTransaction: 1_100, megabytesPerSecond: null);
      });
      waitingWrite.Start();
      Thread.Sleep(100);
      turn.Dispose();
      waitingWrite.Join();
    }

    log.WaitForTriesToEnd(library.Path);
    Require(log.Lines.Count == 1 && !log.Lines[0]["emptied"]!.GetValue<bool>(), $"The forced checkpoint ends as failed at its time limit; lines: {log}.");
    using (var probe = PipelineSqlite.OpenReadWrite(library.Path))
    {
      var answer = PassiveCheckpoint(probe);
      Require(answer[0] == 0 && answer[1] == answer[2], $"The writer's next PASSIVE checkpoint copied the pages the forced one did not; a check after it answers {string.Join(", ", answer)}.");
    }

    Require(new FileInfo(library.Path).Length > 16L * 1024 * 1024, "The 16 MB are in the database file.");
    WriteMegabytes(writer, library.Path, Small, megabytes: 5, pagesPerTransaction: 1_300, megabytesPerSecond: null);
    log.WaitForTriesToEnd(library.Path);
    Require(log.Lines.Count == 2 && log.Lines[1]["emptied"]!.GetValue<bool>(), $"The following forced checkpoint empties the file; lines: {log}.");
    Require(log.Lines[1]["walBytesAfter"]!.GetValue<long>() == 0, $"It leaves 0 bytes; got {log.Lines[1].ToJsonString()}.");
  }

  private static void AStopEmptiesTheWriteAheadFile()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture("wal.checkpoint.stop");
    using (var writer = PipelineSqlite.OpenWriter(library.Path))
    {
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 8, pagesPerTransaction: 256, megabytesPerSecond: null);
    }

    // Pooled connections stay open after they are disposed; one more is open now.
    PipelineSqlite.OpenRead(library.Path).Dispose();
    PipelineSqlite.OpenReadWrite(library.Path).Dispose();
    using var open = PipelineSqlite.OpenRead(library.Path);
    Require(PipelineSqlite.WalBytes(library.Path) > 8L * 1024 * 1024, "The 8 MB are in the write-ahead file.");
    PipelineSqlite.CheckpointAtStop(library.Path);
    Require(PipelineSqlite.WalBytes(library.Path) == 0, $"A stop leaves a write-ahead file of 0 bytes; it is {PipelineSqlite.WalBytes(library.Path):N0}.");
    Require(log.Lines.Count == 1 && !log.Lines[0]["busy"]!.GetValue<bool>(), $"The stop writes one line; got {log}.");

    using (var writer = PipelineSqlite.OpenWriter(library.Path))
    {
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 2, pagesPerTransaction: 256, megabytesPerSecond: null);
    }

    var wal = PipelineSqlite.WalBytes(library.Path);
    using (PipelineSqlite.ReadSnapshot(open))
    {
      ReadOneRow(open);
      PipelineSqlite.CheckpointAtStop(library.Path);
    }

    Require(log.Lines.Count == 2 && log.Lines[1]["busy"]!.GetValue<bool>(), $"With a read open the stop throws nothing and its line says busy; got {log}.");
    Require(PipelineSqlite.WalBytes(library.Path) == wal, "With a read open the write-ahead file stays.");
  }

  private static void Tier2DrainsSlowOverlappingReadersAndResetsTheWriteAheadFile()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      LargeBytes = 1024 * 1024,
      EmergencyWalBytes = 4L * 1024 * 1024,
      Gap = TimeSpan.FromMilliseconds(50),
      EmergencyGap = TimeSpan.FromMilliseconds(100),
      LongestGap = TimeSpan.FromMilliseconds(400),
      DrainTimeout = TimeSpan.FromSeconds(5),
    };

    var interactiveRunning = true;
    var interactiveCount = 0;
    var maxInteractiveMilliseconds = 0L;
    Exception? interactiveError = null;
    var interactiveThread = new Thread(() =>
    {
      try
      {
        using var interactive = PipelineSqlite.OpenInteractiveWriter(library.Path);
        while (Volatile.Read(ref interactiveRunning))
        {
          var watch = Stopwatch.StartNew();
          using (PipelineSqlite.TakeWriteTurn(library.Path, WriteTurnPriority.Interactive))
          {
            using var command = interactive.CreateCommand();
            command.CommandText = "INSERT INTO probe (bytes) VALUES (randomblob(4000));";
            command.ExecuteNonQuery();
            PipelineSqlite.NoteCommit(interactive, library.Path);
          }

          watch.Stop();
          Interlocked.Increment(ref interactiveCount);
          long current;
          do
          {
            current = Volatile.Read(ref maxInteractiveMilliseconds);
          }
          while (watch.ElapsedMilliseconds > current && Interlocked.CompareExchange(ref maxInteractiveMilliseconds, watch.ElapsedMilliseconds, current) != current);

          Thread.Sleep(25);
        }
      }
      catch (Exception exception)
      {
        interactiveError = exception;
      }
    });

    using (var readers = new OverlappingReaders(library.Path, count: 5, holdMilliseconds: 500))
    {
      interactiveThread.Start();
      try
      {
        using var writer = PipelineSqlite.OpenWriter(library.Path);
        WriteMegabytes(writer, library.Path, limits, megabytes: 24, pagesPerTransaction: 128, megabytesPerSecond: 16);
        log.WaitForTriesToEnd(library.Path);
      }
      finally
      {
        Volatile.Write(ref interactiveRunning, false);
        interactiveThread.Join();
      }

      Require(readers.Running, "The slow overlapping readers stayed alive.");
      Require(interactiveError is null, $"Interactive writes failed: {interactiveError?.Message}");
      Require(interactiveCount > 0, "Interactive writes ran during the import.");
      Require(maxInteractiveMilliseconds < 4_000, $"Interactive writes stayed unblocked; max latency was {maxInteractiveMilliseconds} ms.");

      var tier2Lines = log.Lines.Where(line => line["tier"]?.GetValue<int>() == 2).ToList();
      Require(tier2Lines.Count >= 1, $"Tier 2 engaged under continuous slow overlapping readers; lines: {log}.");
      Require(tier2Lines.Any(line => line["drained"]?.GetValue<bool>() == true && line["emptied"]!.GetValue<bool>()),
          $"At least one Tier-2 forced checkpoint drained readers and reset the WAL; lines: {log}.");

      var wal = PipelineSqlite.WalBytes(library.Path);
      Require(wal < 12L * 1024 * 1024, $"Tier 2 kept the WAL bounded instead of growing to 24 MB; it is {wal:N0} bytes.");

      var diagnosticLog = Path.Combine(Path.GetDirectoryName(library.Path)!, "wal-checkpoints.log");
      Require(File.Exists(diagnosticLog), "Tier-2 forced checkpoint lines are persisted to wal-checkpoints.log.");
      var persisted = File.ReadAllText(diagnosticLog);
      Require(persisted.Contains("\"event\":\"wal.checkpoint.forced\"", StringComparison.Ordinal) && persisted.Contains("\"tier\":2", StringComparison.Ordinal),
          $"wal-checkpoints.log contains the Tier-2 wal.checkpoint.forced JSON line; got: {persisted}");
    }
  }

  private static void AboveEmergencyCeilingRetryGapStaysCappedAtEmergencyGap()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      LargeBytes = 512 * 1024,
      EmergencyWalBytes = 1024 * 1024,
      Gap = TimeSpan.FromMilliseconds(50),
      EmergencyGap = TimeSpan.FromMilliseconds(100),
      LongestGap = TimeSpan.FromMilliseconds(1_000),
      BusyTimeout = TimeSpan.FromMilliseconds(50),
      DrainTimeout = TimeSpan.FromMilliseconds(120),
    };

    var readerLine = LineHere() + 1;
    using var reader = PipelineSqlite.OpenRead(library.Path);
    using var snapshot = PipelineSqlite.ReadSnapshot(reader);
    ReadOneRow(reader);

    using var writer = PipelineSqlite.OpenWriter(library.Path);
    WriteMegabytes(writer, library.Path, limits: null, megabytes: 3, pagesPerTransaction: 128, megabytesPerSecond: null);

    void Write() => WriteMegabytes(writer, library.Path, limits, megabytes: 1, pagesPerTransaction: 64, megabytesPerSecond: 10);
    log.WaitForLines(2, TimeSpan.FromSeconds(30), Write);
    log.WaitForTriesToEnd(library.Path);

    Require(log.Lines.Count >= 2, $"Expected at least two Tier-2 lines; got {log}.");
    Require(log.Lines.All(line => line["tier"]?.GetValue<int>() == 2 && !line["emptied"]!.GetValue<bool>()),
        $"All tries above EmergencyWalBytes ran as failed Tier-2 checkpoints; got {log}.");
    var gap = PipelineSqlite.ForcedCheckpointGap(library.Path);
    Require(gap == limits.EmergencyGap, $"Retry gap above EmergencyWalBytes stayed capped at {limits.EmergencyGap}; got {gap}.");

    var diagnosticLog = Path.Combine(Path.GetDirectoryName(library.Path)!, "wal-checkpoints.log");
    Require(File.Exists(diagnosticLog), "Failed Tier-2 forced checkpoint lines are persisted to wal-checkpoints.log.");
    var persisted = File.ReadAllText(diagnosticLog);
    Require(persisted.Contains($"\"line\":{readerLine}", StringComparison.Ordinal),
        $"wal-checkpoints.log persisted connection samples for line {readerLine}; got: {persisted}");
  }

  private static void InteractiveRequestsCompleteImmediatelyDuringTier2ReaderDrain()
  {
    Require(!PipelineSqlite.IsInteractiveRequest, "Interactive flag is false outside a request scope.");
    using (var outer = PipelineSqlite.BeginInteractiveRequest())
    {
      Require(PipelineSqlite.IsInteractiveRequest, "Interactive flag is true inside outer scope.");
      using (var inner = PipelineSqlite.BeginInteractiveRequest())
      {
        Require(PipelineSqlite.IsInteractiveRequest, "Interactive flag stays true inside nested scope.");
        inner.Dispose();
      }

      Require(PipelineSqlite.IsInteractiveRequest, "Disposing nested scope keeps outer scope active.");
      outer.Dispose();
      outer.Dispose();
    }

    Require(!PipelineSqlite.IsInteractiveRequest, "Interactive flag resets after scope disposal.");

    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      LargeBytes = 512 * 1024,
      EmergencyWalBytes = 1024 * 1024,
      TurnCopyBytes = 512 * 1024,
      Gap = TimeSpan.FromMilliseconds(50),
      EmergencyGap = TimeSpan.FromMilliseconds(100),
      LongestGap = TimeSpan.FromMilliseconds(400),
      DrainTimeout = TimeSpan.FromSeconds(2),
    };

    using var heldConnection = PipelineSqlite.OpenRead(library.Path);
    var heldSnapshot = PipelineSqlite.ReadSnapshot(heldConnection);
    var heldDisposed = false;
    try
    {
      ReadOneRow(heldConnection);
      using var writer = PipelineSqlite.OpenWriter(library.Path);
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 5, pagesPerTransaction: 128, megabytesPerSecond: null);
      PipelineSqlite.CheckpointIfDue(writer, library.Path, limits);

      WaitUntil(() => PipelineSqlite.IsDrainingReads(library.Path), TimeSpan.FromSeconds(5), "Tier-2 drain should engage.");

      var backgroundStarted = new ManualResetEventSlim(false);
      var backgroundEntered = new ManualResetEventSlim(false);
      Exception? backgroundError = null;
      var backgroundThread = new Thread(() =>
      {
        try
        {
          backgroundStarted.Set();
          using var blocked = PipelineSqlite.OpenRead(library.Path);
          using var snapshot = PipelineSqlite.ReadSnapshot(blocked);
          ReadOneRow(blocked);
          backgroundEntered.Set();
        }
        catch (Exception ex)
        {
          backgroundError = ex;
        }
      });
      backgroundThread.Start();
      Require(backgroundStarted.Wait(TimeSpan.FromSeconds(5)), "Background reader thread started.");
      Thread.Sleep(25);
      Require(!backgroundEntered.IsSet, "Non-interactive background read waits while Tier-2 drain is active.");

      // Warm connection pool path outside timing noise? No: test full OpenRead + ReadSnapshot + query inside interactive scope.
      var watch = Stopwatch.StartNew();
      using (PipelineSqlite.BeginInteractiveRequest())
      {
        using var interactive = PipelineSqlite.OpenRead(library.Path);
        using (PipelineSqlite.ReadSnapshot(interactive))
        {
          ReadOneRow(interactive);
        }
      }

      watch.Stop();
      Require(watch.ElapsedMilliseconds < 50, $"Interactive request read must complete in < 50 ms during active Tier-2 drain; took {watch.ElapsedMilliseconds} ms.");
      Require(PipelineSqlite.IsDrainingReads(library.Path), "Interactive read finished while Tier-2 drain was still actively waiting.");
      Require(PipelineSqlite.ActivePipelineReaders(library.Path) == 1, $"Interactive ReadSnapshot must not alter active pipeline reader accounting; expected 1, got {PipelineSqlite.ActivePipelineReaders(library.Path)}.");

      heldSnapshot.Dispose();
      heldDisposed = true;
      log.WaitForTriesToEnd(library.Path);
      backgroundThread.Join(TimeSpan.FromSeconds(10));
      Require(!backgroundThread.IsAlive && backgroundEntered.IsSet && backgroundError is null,
          $"Background reader resumes once drain ends; error: {backgroundError?.Message}");
      Require(PipelineSqlite.ActivePipelineReaders(library.Path) == 0, $"Active pipeline readers returned to 0; got {PipelineSqlite.ActivePipelineReaders(library.Path)}.");
    }
    finally
    {
      if (!heldDisposed)
      {
        heldSnapshot.Dispose();
      }
    }
  }

  private static void OpenReadMultiStatementConnectionNeverSelfDeadlocksDuringTier2Drain()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      LargeBytes = 512 * 1024,
      EmergencyWalBytes = 1024 * 1024,
      TurnCopyBytes = 512 * 1024,
      Gap = TimeSpan.FromMilliseconds(50),
      EmergencyGap = TimeSpan.FromMilliseconds(100),
      LongestGap = TimeSpan.FromMilliseconds(400),
      DrainTimeout = TimeSpan.FromSeconds(2),
    };

    using var writer = PipelineSqlite.OpenWriter(library.Path);
    WriteMegabytes(writer, library.Path, limits: null, megabytes: 1, pagesPerTransaction: 64, megabytesPerSecond: null);

    using var reader = PipelineSqlite.OpenRead(library.Path);
    using var firstCommand = reader.CreateCommand();
    firstCommand.CommandText = "SELECT id FROM probe ORDER BY id;";
    using (var rows = firstCommand.ExecuteReader())
    {
      Require(rows.Read(), "First statement opened a read transaction on the connection.");
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 5, pagesPerTransaction: 128, megabytesPerSecond: null);
      PipelineSqlite.CheckpointIfDue(writer, library.Path, limits);

      WaitUntil(() => PipelineSqlite.IsDrainingReads(library.Path), TimeSpan.FromSeconds(5), "Tier-2 drain should engage while connection holds statement 1.");

      // A second statement on the already-open non-interactive connection must NOT block on WaitIfDrainingReads.
      var watch = Stopwatch.StartNew();
      ReadOneRow(reader);
      watch.Stop();
      Require(watch.ElapsedMilliseconds < 50, $"Second statement on already-open OpenRead connection must not stall during Tier-2 drain; took {watch.ElapsedMilliseconds} ms.");
      Require(PipelineSqlite.IsDrainingReads(library.Path), "Second statement finished while Tier-2 drain was still waiting on statement 1.");
    }

    log.WaitForTriesToEnd(library.Path);
    Require(log.Lines.Count >= 1 && log.Lines[^1]["emptied"]!.GetValue<bool>(),
        $"Once the multi-statement reader closed, the Tier-2 checkpoint emptied the WAL; lines: {log}.");
  }

  private static void Tier2DrainTimeoutAboveTurnCopyBudgetTakesNoWriteTurnAndBacksOffExponentially()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      LargeBytes = 512 * 1024,
      EmergencyWalBytes = 1024 * 1024,
      TurnCopyBytes = 512 * 1024,
      Gap = TimeSpan.FromMilliseconds(50),
      EmergencyGap = TimeSpan.FromMilliseconds(75),
      LongestGap = TimeSpan.FromMilliseconds(400),
      BusyTimeout = TimeSpan.FromMilliseconds(50),
      DrainTimeout = TimeSpan.FromMilliseconds(150),
    };

    using var reader = PipelineSqlite.OpenRead(library.Path);
    using var snapshot = PipelineSqlite.ReadSnapshot(reader);
    ReadOneRow(reader);

    using var writer = PipelineSqlite.OpenWriter(library.Path);
    WriteMegabytes(writer, library.Path, limits: null, megabytes: 5, pagesPerTransaction: 128, megabytesPerSecond: null);

    // Hold the write turn across the entire first forced attempt: proving ForceCheckpoint acquires ZERO write-turn tickets.
    using (PipelineSqlite.TakeWriteTurn(library.Path))
    {
      var ticketsBefore = PipelineSqlite.TicketsTaken(library.Path);
      PipelineSqlite.CheckpointIfDue(writer, library.Path, limits);
      WaitUntil(() => log.Lines.Count >= 1, TimeSpan.FromSeconds(5), "Tier-2 drain timeout above TurnCopyBytes should end without waiting for WriteTurn.");
      var ticketsAfter = PipelineSqlite.TicketsTaken(library.Path);
      Require(ticketsAfter == ticketsBefore, $"Failed Tier-2 drain must acquire zero WriteTurn tickets; before={ticketsBefore}, after={ticketsAfter}.");
    }

    var first = log.Lines[0];
    Require(first["tier"]?.GetValue<int>() == 2
        && !first["emptied"]!.GetValue<bool>()
        && first["drained"]?.GetValue<bool>() == false
        && first["heldMilliseconds"]!.GetValue<long>() == 0
        && first["answers"]!.AsArray().Count == 0,
        $"Timed-out Tier-2 drain pinning > TurnCopyBytes must not enter WriteTurn; got {first.ToJsonString()}.");
    Require(first["beforeTurn"]!.AsArray().Count == 1,
        $"DrainAndCopyBeforeTurn must wait for active readers before calling PASSIVE instead of spinning every 50 ms; got {first.ToJsonString()}.");
    Require(PipelineSqlite.ForcedCheckpointGap(library.Path) == TimeSpan.FromMilliseconds(100),
        $"First failed drain doubles gap to 100 ms (past EmergencyGap 75 ms); got {PipelineSqlite.ForcedCheckpointGap(library.Path)}.");

    void Write() => WriteMegabytes(writer, library.Path, limits, megabytes: 1, pagesPerTransaction: 64, megabytesPerSecond: 10);
    log.WaitForLines(2, TimeSpan.FromSeconds(30), Write);
    log.WaitForTriesToEnd(library.Path);
    Require(PipelineSqlite.ForcedCheckpointGap(library.Path) == TimeSpan.FromMilliseconds(200),
        $"Second failed drain doubles gap to 200 ms; got {PipelineSqlite.ForcedCheckpointGap(library.Path)}.");

    log.WaitForLines(3, TimeSpan.FromSeconds(30), Write);
    log.WaitForTriesToEnd(library.Path);
    Require(PipelineSqlite.ForcedCheckpointGap(library.Path) == limits.LongestGap,
        $"Third failed drain doubles gap to LongestGap ({limits.LongestGap}); got {PipelineSqlite.ForcedCheckpointGap(library.Path)}.");
    Require(log.Lines.All(line => line["heldMilliseconds"]!.GetValue<long>() == 0 && line["answers"]!.AsArray().Count == 0),
        $"None of the failed drain attempts held the WriteTurn; lines: {log}.");
  }

  private static void ConnectionPragmasAndOptimizeAreActive()
  {
    using var library = new TestLibrary();
    using (var read = PipelineSqlite.OpenRead(library.Path))
    {
      Require(PragmaInt64(read, "temp_store") == 2, $"OpenRead temp_store must be MEMORY (2); got {PragmaInt64(read, "temp_store")}.");
      Require(PragmaInt64(read, "cache_size") == -32768, $"OpenRead cache_size must be -32768; got {PragmaInt64(read, "cache_size")}.");
      Require(PragmaInt64(read, "mmap_size") == 1073741824, $"OpenRead mmap_size must be 1073741824; got {PragmaInt64(read, "mmap_size")}.");
    }

    using (var writer = PipelineSqlite.OpenWriter(library.Path))
    {
      Require(PragmaInt64(writer, "temp_store") == 2, $"OpenWriter temp_store must be MEMORY (2); got {PragmaInt64(writer, "temp_store")}.");
      Require(PragmaInt64(writer, "cache_size") == -131072, $"OpenWriter cache_size must be -131072; got {PragmaInt64(writer, "cache_size")}.");
      Require(PragmaInt64(writer, "mmap_size") == 1073741824, $"OpenWriter mmap_size must be 1073741824; got {PragmaInt64(writer, "mmap_size")}.");
      Require(PragmaInt64(writer, "journal_size_limit") == 67108864, $"OpenWriter journal_size_limit must be 67108864; got {PragmaInt64(writer, "journal_size_limit")}.");
    }

    using (var readWrite = PipelineSqlite.OpenReadWrite(library.Path))
    {
      Require(PragmaInt64(readWrite, "wal_autocheckpoint") == 0, $"OpenReadWrite must disable uncoordinated wal_autocheckpoint; got {PragmaInt64(readWrite, "wal_autocheckpoint")}.");
    }

    PipelineSqlite.Optimize(library.Path);
    var missingPath = Path.Combine(Path.GetTempPath(), "minnex-optimize-missing-" + Guid.NewGuid().ToString("N"), "library.sqlite");
    PipelineSqlite.Optimize(missingPath);
  }

  private static void LibraryFeedMultiChunkBuildOpensShortConnectionPerChunk()
  {
    var library = new LibraryViewTestLibrary();
    try
    {
      for (var index = 0; index < 16; index++)
      {
        library.AddItem($"chunk-{index:D2}", $"2025/photo-{index:D2}.jpg", capturedAt: $"2025-01-{(index % 28) + 1:D2}T10:00:00Z");
      }

      var recorder = new RecordingRowSource();
      var options = LibraryViewTestLibrary.FastOptions with { BuildChunk = 4, FirstBuildChunk = 4 };
      var feed = library.StartFeedAsync(rowSources: new ILibraryRowSource[] { recorder }, options: options).GetAwaiter().GetResult();

      Require(recorder.Connections.Count >= 4, $"Initial multi-chunk build must execute at least 4 chunks; got {recorder.Connections.Count}.");
      Require(recorder.DistinctConnectionCount == recorder.Connections.Count,
          $"Initial multi-chunk build must open a fresh connection per chunk instead of holding one across chunks; saw {recorder.DistinctConnectionCount} distinct connections across {recorder.Connections.Count} chunks.");
      Require(recorder.AllPreviousClosed, "Each chunk connection in initial build must be closed before the next chunk starts.");

      recorder.Reset();
      feed.Publish(new LibraryChange(Array.Empty<string>(), LibraryChangeCause.Sweep, WholeLibrary: true));
      feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();

      Require(recorder.Connections.Count >= 4, $"Whole-library refresh cycle must execute at least 4 chunks; got {recorder.Connections.Count}.");
      Require(recorder.DistinctConnectionCount == recorder.Connections.Count,
          $"Whole-library refresh cycle must open a fresh connection per chunk; saw {recorder.DistinctConnectionCount} distinct connections across {recorder.Connections.Count} chunks.");
      Require(recorder.AllPreviousClosed, "Each chunk connection in whole-library refresh must be closed before the next chunk starts.");
    }
    finally
    {
      library.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
  }

  private static void BackgroundScopeResetsInteractiveRequestInsideTaskRun()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      LargeBytes = 512 * 1024,
      EmergencyWalBytes = 1024 * 1024,
      TurnCopyBytes = 512 * 1024,
      Gap = TimeSpan.FromMilliseconds(50),
      EmergencyGap = TimeSpan.FromMilliseconds(100),
      LongestGap = TimeSpan.FromMilliseconds(400),
      DrainTimeout = TimeSpan.FromSeconds(2),
    };

    using (PipelineSqlite.BeginInteractiveRequest())
    {
      Require(PipelineSqlite.IsInteractiveRequest, "Outer HTTP request flow has IsInteractiveRequest == true.");

      // Verify raw Task.Run inherits AsyncLocal, while BeginBackgroundScope clears it inside the Task.Run
      // without mutating the outer HTTP request thread.
      var inheritedInsideTask = Task.Run(() => PipelineSqlite.IsInteractiveRequest).GetAwaiter().GetResult();
      Require(inheritedInsideTask, "Task.Run without BeginBackgroundScope inherits AsyncLocal InteractiveRequest.");

      var insideBackground = Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        return PipelineSqlite.IsInteractiveRequest;
      }).GetAwaiter().GetResult();
      Require(!insideBackground, "BeginBackgroundScope must reset IsInteractiveRequest to false inside Task.Run.");
      Require(PipelineSqlite.IsInteractiveRequest, "Outer HTTP request thread must retain IsInteractiveRequest == true after background Task.Run.");

      // Prove a background Task.Run spawned from an interactive request IS blocked by an active Tier-2 drain.
      using var heldConnection = PipelineSqlite.OpenRead(library.Path);
      using (PipelineSqlite.BeginBackgroundScope())
      {
        var heldSnapshot = PipelineSqlite.ReadSnapshot(heldConnection);
        try
        {
          ReadOneRow(heldConnection);
          using var writer = PipelineSqlite.OpenWriter(library.Path);
          WriteMegabytes(writer, library.Path, limits: null, megabytes: 5, pagesPerTransaction: 128, megabytesPerSecond: null);
          PipelineSqlite.CheckpointIfDue(writer, library.Path, limits);

          WaitUntil(() => PipelineSqlite.IsDrainingReads(library.Path), TimeSpan.FromSeconds(5), "Tier-2 drain should engage.");

          var bgStarted = new ManualResetEventSlim(false);
          var bgEntered = new ManualResetEventSlim(false);
          Task bgTask;
          using (PipelineSqlite.BeginInteractiveRequest())
          {
            bgTask = Task.Run(() =>
            {
              using var _ = PipelineSqlite.BeginBackgroundScope();
              bgStarted.Set();
              using var conn = PipelineSqlite.OpenRead(library.Path);
              ReadOneRow(conn);
              bgEntered.Set();
            });
          }

          Require(bgStarted.Wait(TimeSpan.FromSeconds(5)), "Background Task.Run started.");
          Thread.Sleep(50);
          Require(!bgEntered.IsSet, "Background Task.Run wrapped in BeginBackgroundScope must wait during Tier-2 drain.");

          heldSnapshot.Dispose();
          Require(bgTask.Wait(TimeSpan.FromSeconds(10)) && bgEntered.IsSet, "Background Task.Run must complete once Tier-2 drain ends.");
          log.WaitForTriesToEnd(library.Path);
        }
        finally
        {
          heldSnapshot.Dispose();
        }
      }
    }

    Require(!PipelineSqlite.IsInteractiveRequest, "IsInteractiveRequest resets to false after outer scope ends.");
  }

  private static void Tier2EmergencyRecoversPromptlyAfterPinningReaderCloses()
  {
    using var library = new TestLibrary();
    using var log = ForcedLines.Capture();
    var limits = Small with
    {
      LargeBytes = 512 * 1024,
      EmergencyWalBytes = 1024 * 1024,
      TurnCopyBytes = 512 * 1024,
      Gap = TimeSpan.FromMilliseconds(750),
      EmergencyGap = TimeSpan.FromMilliseconds(50),
      LongestGap = TimeSpan.FromSeconds(30),
      BusyTimeout = TimeSpan.FromMilliseconds(50),
      DrainTimeout = TimeSpan.FromMilliseconds(120),
    };

    using var reader = PipelineSqlite.OpenRead(library.Path);
    var snapshot = PipelineSqlite.ReadSnapshot(reader);
    try
    {
      ReadOneRow(reader);
      using var writer = PipelineSqlite.OpenWriter(library.Path);
      WriteMegabytes(writer, library.Path, limits: null, megabytes: 5, pagesPerTransaction: 128, megabytesPerSecond: null);

      void Trigger() => WriteMegabytes(writer, library.Path, limits, megabytes: 4, pagesPerTransaction: 512, megabytesPerSecond: null);

      // Fail 3 times while the pinning reader stays open so backoff escalates well past EmergencyGap (to 6 s).
      for (var attempt = 1; attempt <= 3; attempt++)
      {
        Trigger();
        log.WaitForLines(attempt, TimeSpan.FromSeconds(10), () => Thread.Sleep(25));
        log.WaitForTriesToEnd(library.Path);
        if (attempt < 3)
        {
          Thread.Sleep((PipelineSqlite.ForcedCheckpointGap(library.Path) ?? limits.Gap) + TimeSpan.FromMilliseconds(25));
        }
      }

      var escalatedGap = PipelineSqlite.ForcedCheckpointGap(library.Path) ?? TimeSpan.Zero;
      Require(escalatedGap >= TimeSpan.FromSeconds(5),
          $"Repeated pinned timeouts should escalate gap to >= 5 s; got {escalatedGap}.");

      // Close the pinning reader: after EmergencyGap (50 ms), the next commit must recognize reader turnover
      // and recover well before the 6-second escalated gap expires, truncating the WAL to 0 bytes.
      snapshot.Dispose();
      Thread.Sleep(limits.EmergencyGap + TimeSpan.FromMilliseconds(25));
      var linesBefore = log.Lines.Count;
      var recoveryClock = Stopwatch.StartNew();
      Trigger();
      log.WaitForLines(linesBefore + 1, TimeSpan.FromSeconds(4), () => Thread.Sleep(25));
      log.WaitForTriesToEnd(library.Path);
      recoveryClock.Stop();

      var recovery = log.Lines[^1];
      Require(recovery["emptied"]!.GetValue<bool>() && recovery["walBytesAfter"]!.GetValue<long>() == 0,
          $"After pinning reader closed, Tier-2 must truncate WAL to 0 bytes; got {recovery.ToJsonString()}.");
      Require(recoveryClock.Elapsed < escalatedGap,
          $"Tier-2 must recover promptly after reader closes instead of waiting for escalated gap ({escalatedGap}); took {recoveryClock.ElapsedMilliseconds} ms.");
    }
    finally
    {
      snapshot.Dispose();
    }
  }

  private static long PragmaInt64(SqliteConnection connection, string pragma)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"PRAGMA {pragma};";
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static void WaitUntil(Func<bool> predicate, TimeSpan timeout, string message)
  {
    var clock = Stopwatch.StartNew();
    while (!predicate() && clock.Elapsed < timeout)
    {
      Thread.Sleep(10);
    }

    Require(predicate(), message);
  }

  private sealed class RecordingRowSource : ILibraryRowSource
  {
    private readonly object gate = new();
    private readonly List<SqliteConnection> connections = new();
    private bool allPreviousClosed = true;

    public IReadOnlyList<SqliteConnection> Connections
    {
      get
      {
        lock (gate)
        {
          return connections.ToArray();
        }
      }
    }

    public int DistinctConnectionCount
    {
      get
      {
        lock (gate)
        {
          return connections.Distinct(ReferenceEqualityComparer.Instance).Count();
        }
      }
    }

    public bool AllPreviousClosed
    {
      get
      {
        lock (gate)
        {
          return allPreviousClosed;
        }
      }
    }

    public void Reset()
    {
      lock (gate)
      {
        connections.Clear();
        allPreviousClosed = true;
      }
    }

    public void Fill(LibraryRowBatch rows, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
    {
      lock (gate)
      {
        if (connections.Count > 0 && connections[^1].State != System.Data.ConnectionState.Closed)
        {
          allPreviousClosed = false;
        }

        connections.Add(connection);
      }
    }
  }

  /// <summary>
  /// Writes about <paramref name="megabytes"/> MB as a pipeline writer does: each transaction in the write turn, its
  /// pages counted, and the checkpoint after the turn (none when <paramref name="limits"/> is null).
  /// </summary>
  private static void WriteMegabytes(SqliteConnection connection, string databasePath, ForcedCheckpointLimits? limits, int megabytes, int pagesPerTransaction, int? megabytesPerSecond)
  {
    var pages = megabytes * 1024 * 1024 / PageBytes;
    var clock = Stopwatch.StartNew();
    for (var written = 0; written < pages; written += pagesPerTransaction)
    {
      using (PipelineSqlite.TakeWriteTurn(databasePath))
      {
        using var transaction = connection.BeginTransaction(deferred: false);
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO probe (bytes) VALUES (randomblob(4000));";
        for (var index = 0; index < pagesPerTransaction; index++)
        {
          insert.ExecuteNonQuery();
        }

        transaction.Commit();
        PipelineSqlite.NoteCommit(connection, databasePath);
      }

      if (limits is not null)
      {
        PipelineSqlite.CheckpointIfDue(connection, databasePath, limits);
      }

      if (megabytesPerSecond is { } rate)
      {
        var ahead = TimeSpan.FromSeconds((written + pagesPerTransaction) * (double)PageBytes / (rate * 1024 * 1024)) - clock.Elapsed;
        if (ahead > TimeSpan.Zero)
        {
          Thread.Sleep(ahead);
        }
      }
    }
  }

  private static long[] PassiveCheckpoint(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
    using var reader = command.ExecuteReader();
    reader.Read();
    return new[] { reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2) };
  }

  private static void ReadOneRow(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*) FROM probe WHERE id = 1;";
    command.ExecuteScalar();
  }

  private static long Count(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*) FROM probe;";
    return (long)command.ExecuteScalar()!;
  }

  private static int LineHere([CallerLineNumber] int line = 0) => line;

  /// <summary>Runs an action once, when disposed or earlier.</summary>
  private sealed class Ending(Action end) : IDisposable
  {
    private Action? pending = end;

    public void Dispose() => Interlocked.Exchange(ref pending, null)?.Invoke();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>A made-up library database in WAL mode with one table of 4,000-byte rows.</summary>
  internal sealed class TestLibrary : IDisposable
  {
    private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "wal-checkpoints", Guid.NewGuid().ToString("N"));

    public TestLibrary()
    {
      Directory.CreateDirectory(root);
      Path = System.IO.Path.Combine(root, "library.sqlite");
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL; CREATE TABLE probe (id INTEGER PRIMARY KEY, bytes BLOB NOT NULL); INSERT INTO probe (bytes) VALUES (randomblob(4000));";
      command.ExecuteNonQuery();
    }

    public string Path { get; }

    public void Dispose()
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  /// <summary>Threads that each hold a read for a while and start the next at once, so reads overlap without a gap.</summary>
  private sealed class OverlappingReaders : IDisposable
  {
    private readonly List<Thread> threads = new();
    private readonly List<Exception> errors = new();
    private readonly CountdownEvent started;
    private volatile bool stopping;

    public OverlappingReaders(string databasePath, int count, int holdMilliseconds)
    {
      started = new CountdownEvent(count);
      for (var index = 0; index < count; index++)
      {
        var offset = index * holdMilliseconds / count;
        var thread = new Thread(() => Read(databasePath, offset, holdMilliseconds)) { IsBackground = true };
        threads.Add(thread);
        thread.Start();
      }

      Require(started.Wait(TestWait.Limit), "Every overlapping reader should acquire its first snapshot.");
    }

    public bool Running => !stopping && threads.All(thread => thread.IsAlive);

    public void Dispose()
    {
      stopping = true;
      threads.ForEach(thread => thread.Join());
      started.Dispose();
      lock (errors)
      {
        Require(errors.Count == 0, $"The readers failed: {string.Join("; ", errors.Select(error => error.Message))}");
      }
    }

    private void Read(string databasePath, int offset, int holdMilliseconds)
    {
      var signalled = false;
      try
      {
        Thread.Sleep(offset);
        using var connection = PipelineSqlite.OpenRead(databasePath);
        while (!stopping)
        {
          using (PipelineSqlite.ReadSnapshot(connection))
          {
            ReadOneRow(connection);
            if (!signalled)
            {
              signalled = true;
              started.Signal();
            }

            Thread.Sleep(holdMilliseconds);
          }
        }
      }
      catch (Exception exception)
      {
        lock (errors)
        {
          errors.Add(exception);
        }
      }
      finally
      {
        if (!signalled)
        {
          started.Signal();
        }
      }
    }
  }

  /// <summary>The engine log lines of one event, read from the engine's output while it is captured.</summary>
  internal sealed class ForcedLines : TextWriter
  {
    private readonly TextWriter original;
    private readonly string eventName;
    private readonly List<(DateTimeOffset At, JsonObject Line)> lines = new();

    private ForcedLines(TextWriter original, string eventName)
    {
      this.original = original;
      this.eventName = eventName;
    }

    public override System.Text.Encoding Encoding => original.Encoding;

    public IReadOnlyList<JsonObject> Lines
    {
      get
      {
        lock (lines)
        {
          return lines.Select(entry => entry.Line).ToArray();
        }
      }
    }

    /// <summary>When each try took the write turn: the time of its line less the time it held the turn.</summary>
    public IReadOnlyList<DateTimeOffset> Starts
    {
      get
      {
        lock (lines)
        {
          return lines.Select(entry => entry.At - TimeSpan.FromMilliseconds(entry.Line["heldMilliseconds"]!.GetValue<long>())).ToArray();
        }
      }
    }

    public static ForcedLines Capture(string eventName = "wal.checkpoint.forced")
    {
      var capture = new ForcedLines(Console.Out, eventName);
      Console.SetOut(capture);
      return capture;
    }

    /// <summary>Waits until no forced checkpoint of the database is due to end: none runs, and the turn is free.</summary>
    public void WaitForTriesToEnd(string databasePath)
    {
      // A forced try holds the write turn while it runs and writes its line right after it.
      for (var round = 0; round < 3; round++)
      {
        Thread.Sleep(150);
        PipelineSqlite.TakeWriteTurn(databasePath).Dispose();
      }

      Thread.Sleep(100);
    }

    /// <summary>Runs <paramref name="write"/> until there are <paramref name="count"/> lines.</summary>
    public void WaitForLines(int count, TimeSpan within, Action write)
    {
      var clock = Stopwatch.StartNew();
      while (Lines.Count < count && clock.Elapsed < within)
      {
        write();
      }

      Require(Lines.Count >= count, $"Expected {count} lines within {within}; got {this}.");
    }

    public override void Write(char value) => original.Write(value);

    public override void Write(string? value) => original.Write(value);

    public override void WriteLine(string? value)
    {
      if (value is not null && value.Contains($"\"event\":\"{eventName}\"", StringComparison.Ordinal))
      {
        lock (lines)
        {
          lines.Add((DateTimeOffset.UtcNow, JsonNode.Parse(value)!.AsObject()));
        }
      }

      original.WriteLine(value);
    }

    public override string ToString()
    {
      lock (lines)
      {
        return string.Join(" | ", lines.Select(entry => entry.Line.ToJsonString()));
      }
    }

    protected override void Dispose(bool disposing)
    {
      if (disposing)
      {
        Console.SetOut(original);
      }

      base.Dispose(disposing);
    }
  }
}
