using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

/// <summary>
/// A lost graphics device: the model lanes make their sessions again and run the work again, the runtime moves the work
/// to the CPU when the device stays lost, the items an earlier run lost to it are tried again, and the files that could
/// not be opened are counted apart from them.
/// </summary>
internal static class DeviceLossTests
{
  private const string DownloadError = "Non-zero status code returned while running WebGpuExecutionProvider node. Name:'MatMul' Status Message: onnxruntime/core/providers/webgpu/buffer_manager.cc:643 BufferManager::Download map_async_result.status == wgpu::MapAsyncStatus::Success was false. Failed to download data";

  public static void Run()
  {
    TheDownloadErrorIsADeviceLoss();
    ALostDeviceGetsANewSessionAndTheItemRunsAgain();
    ADeviceThatStaysLostFailsTheRunAsALossNotAnItemFailure();
    AnErrorOfTheItemIsNotADeviceLoss();
    ADeviceLostWhileTheNewSessionIsMadeFailsTheRunAsALoss();
    TheRuntimeRunsOnANewGraphicsSessionAfterOneLoss();
    TheRuntimeMovesTheWorkToTheCpuWhileTheDeviceStaysLost();
    ItemsAnEarlierRunLostToTheDeviceAreTriedAgainOnce();
    OnlyFilesThatCouldNotBeReadCountAsNotOpened();
    AStepFailureTheImportTriedAgainIsNoLongerCounted();
    ARuntimeFailureLeavesThePhotoWaiting();
    PhotosThatWaitedAreTriedAgainOnceAndAChainStops();
    WaitingPhotosAreCountedUnderTheirStep();
    AJobWithBothGetsBothReruns();
    TheDebugAidFailsRunsAfterTheFirstOnesAsALostDevice();
    AReleaseBuildIgnoresTheDebugAid();
  }

  private static void TheDownloadErrorIsADeviceLoss()
  {
    Require(ModelDeviceLoss.Is(new InvalidOperationException(DownloadError)), "The WebGPU download error is a device loss.");
    Require(ModelDeviceLoss.Is(new InvalidOperationException("The run failed.", new InvalidOperationException(DownloadError))), "A device loss inside another exception is found.");
    Require(ModelDeviceLoss.Is(DownloadError), "A recorded message is read the same way.");
    Require(!ModelDeviceLoss.Is("Truncated file: the file is cut short."), "A message about a file is not a device loss.");
  }

  /// <summary>An inference session that throws the WebGPU download error once: the lane makes a new session and the item runs again.</summary>
  private static void ALostDeviceGetsANewSessionAndTheItemRunsAgain()
  {
    var directory = ModelTestSupport.CreateTempDirectory("device-loss");
    var model = ModelTestSupport.WriteIdentityModel(directory);
    var created = new List<InferenceSession>();
    using var lane = new ModelLane(ModelDevice.Cpu, path => Created(created, ModelSessions.Open(ModelDevice.Cpu, path, 1)), TimeSpan.FromMinutes(1));
    var attempts = 0;

    var result = lane.Submit(model, ModelWorkPriority.Background("test", 0), (session, options) =>
    {
      attempts++;
      if (attempts == 1)
      {
        throw new InvalidOperationException(DownloadError);
      }

      return Identity(session, options, 3f);
    }).GetAwaiter().GetResult();

    Require(result == 3f, "The item runs again and gets its result.");
    Require(attempts == 2, $"The item runs twice, once on each session; ran {attempts} times.");
    Require(created.Count == 2, $"The lane makes a new session after the loss; made {created.Count}.");
    Require(lane.Status().DeviceLosses == 1, "The lane counts the loss.");

    var next = lane.Submit(model, ModelWorkPriority.Background("test", 0), (session, options) => Identity(session, options, 5f)).GetAwaiter().GetResult();
    Require(next == 5f && created.Count == 2, "Later items run on the new session.");
  }

  /// <summary>A session that keeps failing: the request fails as a device loss, so the caller can move the work.</summary>
  private static void ADeviceThatStaysLostFailsTheRunAsALossNotAnItemFailure()
  {
    var directory = ModelTestSupport.CreateTempDirectory("device-loss");
    var model = ModelTestSupport.WriteIdentityModel(directory);
    var created = new List<InferenceSession>();
    using var lane = new ModelLane(ModelDevice.Cpu, path => Created(created, ModelSessions.Open(ModelDevice.Cpu, path, 1)), TimeSpan.FromMinutes(1));

    var thrown = ModelTestSupport.RequireThrows<ModelDeviceLostException>(
        () => lane.Submit<float>(model, ModelWorkPriority.Background("test", 0), (_, _) => throw new InvalidOperationException(DownloadError)).GetAwaiter().GetResult(),
        "A session that is lost again fails the request as a device loss.");

    Require(ModelDeviceLoss.Is(thrown), "The failure keeps the device's error.");
    Require(created.Count == 2, $"The lane tried a second session and no more; made {created.Count}.");
  }

  private static void AnErrorOfTheItemIsNotADeviceLoss()
  {
    var directory = ModelTestSupport.CreateTempDirectory("device-loss");
    var model = ModelTestSupport.WriteIdentityModel(directory);
    var created = new List<InferenceSession>();
    using var lane = new ModelLane(ModelDevice.Cpu, path => Created(created, ModelSessions.Open(ModelDevice.Cpu, path, 1)), TimeSpan.FromMinutes(1));

    ModelTestSupport.RequireThrows<InvalidDataException>(
        () => lane.Submit<float>(model, ModelWorkPriority.Background("test", 0), (_, _) => throw new InvalidDataException("The picture is cut short.")).GetAwaiter().GetResult(),
        "An error of the item fails the item.");

    Require(created.Count == 1 && lane.Status().DeviceLosses == 0, "An error of the item does not make a new session.");
  }

  /// <summary>The device is lost again while the new session is made: the run fails as a loss, so the runtime moves the work.</summary>
  private static void ADeviceLostWhileTheNewSessionIsMadeFailsTheRunAsALoss()
  {
    var directory = ModelTestSupport.CreateTempDirectory("device-loss");
    var model = ModelTestSupport.WriteIdentityModel(directory);
    var created = new List<InferenceSession>();
    var attempts = 0;
    using var lane = new ModelLane(
        ModelDevice.Cpu,
        path => ++attempts == 1 ? Created(created, ModelSessions.Open(ModelDevice.Cpu, path, 1)) : throw new InvalidOperationException(DownloadError),
        TimeSpan.FromMinutes(1));

    var thrown = ModelTestSupport.RequireThrows<ModelDeviceLostException>(
        () => lane.Submit<float>(model, ModelWorkPriority.Background("test", 0), (_, _) => throw new InvalidOperationException(DownloadError)).GetAwaiter().GetResult(),
        "A loss while the new session is made fails the run as a device loss.");

    Require(ModelDeviceLoss.Is(thrown) && attempts == 2, $"The lane made one new session and no more; tried {attempts}.");
  }

  /// <summary>One loss on the graphics lane: the item runs on a new graphics session and nothing moves to the CPU.</summary>
  private static void TheRuntimeRunsOnANewGraphicsSessionAfterOneLoss()
  {
    var directory = ModelTestSupport.CreateTempDirectory("device-loss");
    var model = ModelTestSupport.WriteIdentityModel(directory);
    var graphics = new List<InferenceSession>();
    using var runtime = GraphicsRuntime(directory, graphics);
    var lostOnce = false;

    var result = runtime.RunAsync(model, ModelWorkPriority.Background("test", 0), (session, options) =>
    {
      if (graphics.Contains(session) && !lostOnce)
      {
        lostOnce = true;
        throw new InvalidOperationException(DownloadError);
      }

      return Identity(session, options, 7f);
    }).GetAwaiter().GetResult();

    var status = runtime.Status();
    Require(result == 7f, "The item gets its result.");
    Require(graphics.Count == 2, $"The graphics lane made a new session; made {graphics.Count}.");
    Require(status.CpuFallbacks.Count == 0 && status.GpuLost is null, "One loss moves nothing to the CPU.");
    Require(runtime.DeviceFor(model).IsGpu, "The model stays on the graphics device.");
  }

  /// <summary>A device that stays lost: the batch work runs on the CPU, says why, and tries the device again after the pause.</summary>
  private static void TheRuntimeMovesTheWorkToTheCpuWhileTheDeviceStaysLost()
  {
    var directory = ModelTestSupport.CreateTempDirectory("device-loss");
    var model = ModelTestSupport.WriteIdentityModel(directory);
    var graphics = new List<InferenceSession>();
    var now = new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
    using var runtime = GraphicsRuntime(directory, graphics);
    runtime.UtcNow = () => now;
    var deviceLost = true;
    var onGraphics = 0;
    var onCpu = 0;

    float Work(InferenceSession session, RunOptions options)
    {
      if (graphics.Contains(session))
      {
        onGraphics++;
        if (deviceLost)
        {
          throw new InvalidOperationException(DownloadError);
        }
      }
      else
      {
        onCpu++;
      }

      return Identity(session, options, 9f);
    }

    var first = runtime.RunAsync(model, ModelWorkPriority.Background("test", 0), Work).GetAwaiter().GetResult();
    Require(first == 9f, "The item is not failed: it runs on the CPU.");
    Require(onGraphics == 2 && onCpu == 1, $"The item ran on the graphics device twice and then on the CPU; ran {onGraphics} and {onCpu}.");
    Require(runtime.Status().GpuLost is not null, "The status says the graphics device is lost.");
    Require(!runtime.DeviceFor(model).IsGpu, "The batch work is on the CPU while the device is lost.");

    var made = graphics.Count;
    var second = runtime.RunAsync(model, ModelWorkPriority.Background("test", 0), Work).GetAwaiter().GetResult();
    Require(second == 9f && graphics.Count == made && onGraphics == 2 && onCpu == 2, "Later items run on the CPU at once, without a new graphics session.");

    deviceLost = false;
    now += ModelRuntime.GpuLostPause + TimeSpan.FromSeconds(1);
    var third = runtime.RunAsync(model, ModelWorkPriority.Background("test", 0), Work).GetAwaiter().GetResult();
    Require(third == 9f && onGraphics == 3, "After the pause the graphics device takes the work again, without a restart.");
    Require(runtime.Status().GpuLost is null && runtime.DeviceFor(model).IsGpu, "The status no longer says the device is lost.");
  }

  /// <summary>Items that failed with the device's error in an earlier run are tried again at the next start, and only once.</summary>
  private static void ItemsAnEarlierRunLostToTheDeviceAreTriedAgainOnce()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var lostJob = CreateFinishedJob(database, "job_lost", "subtask_job_lost_metadata_extraction", DownloadError);
    CreateFinishedJob(database, "job_plain", "subtask_job_plain_metadata_extraction", "Test extraction failure");
    var reruns = new PipelineRerunService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        jobIdFactory: Ids("job_lost_again", "job_unexpected"));

    var first = DeviceLossRetry.Run(database.Path, reruns);

    Require(first.Count == 1 && first[0].JobId == lostJob && first[0].RerunJobId == "job_lost_again", "Only the job whose items the device lost gets a rerun.");
    Require(Scalar<string>(database.Path, "SELECT rerun_scope FROM jobs WHERE id = 'job_lost_again';") == "failed", "The rerun takes the failed items.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs WHERE source_job_id = 'job_plain';") == 0, "A job with an ordinary failure is left as it is.");

    var second = DeviceLossRetry.Run(database.Path, reruns);
    Require(second.Count == 0, "The next start makes no second rerun for the same failures.");
  }

  /// <summary>A step that fails for its own reason is counted under its step, not as a file that could not be opened.</summary>
  private static void OnlyFilesThatCouldNotBeReadCountAsNotOpened()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    CreateFinishedJob(database, "job_mixed", "subtask_job_mixed_metadata_extraction", "Test extraction failure");
    Execute(database.Path, """
        UPDATE job_subtasks SET stage_id = 'detect_sensitivity', failed_items = 1, completed_items = 2 WHERE id = 'subtask_job_mixed_discovery';
        UPDATE job_subtask_items SET state = 'failed', error_message = 'The model did not run.' WHERE subtask_id = 'subtask_job_mixed_discovery' AND item_index = 0;
        """);

    var problems = ImportProblems.Read(database.Path, "job_mixed") ?? throw new InvalidOperationException("The import has no problems document.");

    var failed = problems["failed"]!.AsObject();
    Require(failed["total"]!.GetValue<long>() == 1, $"Only the file the extraction could not read counts as not opened; counted {failed["total"]}.");
    Require(failed["files"]!.AsArray().Single()!["stage"]!.GetValue<string>() == "metadata_extraction", "The file that could not be read is the extraction's.");
    var steps = problems["stepsFailed"]!.AsArray().Select(step => (Stage: step!["stage"]!.GetValue<string>(), Items: step["items"]!.GetValue<long>())).ToArray();
    Require(steps.SequenceEqual(new[] { ("detect_sensitivity", 1L) }), $"The step that failed is counted under its name; got {string.Join(", ", steps)}.");
  }

  /// <summary>A failure of the model runtime leaves the photo waiting; a failure of the photo fails it.</summary>
  private static void ARuntimeFailureLeavesThePhotoWaiting()
  {
    var lost = AiResults.FromException(new ModelDeviceLostException("The device was lost again", new InvalidOperationException(DownloadError)));
    var noSession = AiResults.FromException(new ModelSessionException("No session for vision_model.onnx on CPU: out of memory"));
    var picture = AiResults.FromException(new InvalidDataException("The picture is cut short."));
    Require(lost.BlockedReason == AiResults.ModelRuntimeWaitingReason && noSession.BlockedReason == AiResults.ModelRuntimeWaitingReason, "A lost device or a missing session leaves the photo waiting for the model runtime.");
    Require(picture.BlockedReason is null && picture.ErrorMessage == "The picture is cut short.", "An error of the photo fails it.");
    Require(PipelineItemStore.ModelUnavailableReasons.Contains(AiResults.ModelRuntimeWaitingReason), "A resumed or restarted job takes the waiting photos up again.");
  }

  /// <summary>
  /// A finished job with photos that waited for the model runtime gets one rerun of its pending photos. A rerun that
  /// waited again gets its own, until a chain of <see cref="DeviceLossRetry.MostReruns"/> reruns stops.
  /// </summary>
  private static void PhotosThatWaitedAreTriedAgainOnceAndAChainStops()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var job = CreateFinishedJob(database, "job_wait", "subtask_job_wait_metadata_extraction", "unused");
    Wait(database.Path, "subtask_job_wait_metadata_extraction", "2026-01-01T00:00:01.000Z");
    var clock = DateTimeOffset.Parse("2026-01-01T00:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture);
    var reruns = new PipelineRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), () => clock, jobIdFactory: Ids("job_wait_1", "job_wait_2", "job_wait_3", "job_wait_4"));

    var first = DeviceLossRetry.Run(database.Path, reruns);
    Require(first.Count == 1 && first[0] == (job, "job_wait_1"), "The job whose photos waited gets a rerun.");
    Require(Scalar<string>(database.Path, "SELECT rerun_scope FROM jobs WHERE id = 'job_wait_1';") == "pending", "The rerun takes the pending photos, which the waiting ones are.");
    Require(DeviceLossRetry.Run(database.Path, reruns).Count == 0, "The next look makes no second rerun for the same photos.");

    // Each rerun waits again; the retry follows it until the chain is as long as it may be.
    for (var depth = 1; depth <= DeviceLossRetry.MostReruns; depth++)
    {
      var rerun = $"job_wait_{depth}";
      clock = clock.AddMinutes(10);
      var at = clock.AddSeconds(-30).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
      Execute(database.Path, $"UPDATE jobs SET state = 'completed_with_errors' WHERE id = '{rerun}';");
      Execute(
          database.Path,
          $"UPDATE job_subtask_items SET state = 'blocked', blocked_reason = $waiting, completed_at = $at WHERE job_id = '{rerun}' AND item_index = (SELECT MIN(item_index) FROM job_subtask_items WHERE job_id = '{rerun}'); UPDATE job_subtasks SET blocked_items = (SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = job_subtasks.id AND state = 'blocked') WHERE job_id = '{rerun}';",
          ("$waiting", AiResults.ModelRuntimeWaitingReason),
          ("$at", at));
      var made = DeviceLossRetry.Run(database.Path, reruns);
      var expected = depth < DeviceLossRetry.MostReruns ? 1 : 0;
      Require(made.Count == expected, $"After {depth} reruns the retry makes {expected}; it made {made.Count}.");
    }
  }

  /// <summary>A job with items a lost device failed and photos that waited gets both reruns: the failed rerun does not take the waiting photos.</summary>
  private static void AJobWithBothGetsBothReruns()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var job = CreateFinishedJob(database, "job_both", "subtask_job_both_metadata_extraction", DownloadError);
    Execute(
        database.Path,
        "UPDATE job_subtask_items SET state = 'blocked', blocked_reason = $waiting, completed_at = '2026-01-01T00:00:01.000Z' WHERE subtask_id = 'subtask_job_both_metadata_extraction' AND item_index = 2; UPDATE job_subtasks SET blocked_items = 1, completed_items = 1 WHERE id = 'subtask_job_both_metadata_extraction';",
        ("$waiting", AiResults.ModelRuntimeWaitingReason));
    var reruns = new PipelineRerunService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        jobIdFactory: Ids("job_both_failed", "job_both_pending", "job_unexpected"));

    var made = DeviceLossRetry.Run(database.Path, reruns);
    var scopes = made.Select(pair => Scalar<string>(database.Path, $"SELECT rerun_scope FROM jobs WHERE id = '{pair.RerunJobId}';")).Order(StringComparer.Ordinal).ToArray();
    Require(made.All(pair => pair.JobId == job) && scopes.SequenceEqual(new[] { "failed", "pending" }), $"The job gets a rerun of its failed items and one of its waiting photos; got {string.Join(", ", scopes)}.");
    Require(DeviceLossRetry.Run(database.Path, reruns).Count == 0, "The next look makes neither again.");
  }

  /// <summary>The sheet counts the photos that wait for the model runtime under their step, apart from the failed ones.</summary>
  private static void WaitingPhotosAreCountedUnderTheirStep()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    CreateFinishedJob(database, "job_steps_wait", "subtask_job_steps_wait_metadata_extraction", "unused");
    Execute(database.Path, "UPDATE job_subtasks SET stage_id = 'embed_image' WHERE id = 'subtask_job_steps_wait_metadata_extraction';");
    Wait(database.Path, "subtask_job_steps_wait_metadata_extraction", "2026-01-01T00:00:01.000Z");
    var steps = ImportProblems.Read(database.Path, "job_steps_wait")!["stepsFailed"]!.AsArray()
        .Select(step => (Stage: step!["stage"]!.GetValue<string>(), Items: step["items"]!.GetValue<long>(), Waiting: step["waiting"]!.GetValue<long>())).ToArray();
    Require(steps.SequenceEqual(new[] { ("embed_image", 0L, 1L) }), $"The waiting photo is counted under its step; got {string.Join(", ", steps)}.");
  }

  /// <summary>Turns the failed item of a subtask into a photo that waits for the model runtime.</summary>
  private static void Wait(string databasePath, string subtaskId, string at) => Execute(
      databasePath,
      $"UPDATE job_subtask_items SET state = 'blocked', blocked_reason = $waiting, error_message = NULL, completed_at = $at WHERE subtask_id = '{subtaskId}' AND state = 'failed'; UPDATE job_subtasks SET failed_items = 0, blocked_items = (SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{subtaskId}' AND state = 'blocked') WHERE id = '{subtaskId}';",
      ("$waiting", AiResults.ModelRuntimeWaitingReason),
      ("$at", at));

  /// <summary>The debug aid: runs after the first N on a graphics device fail as a lost device, M times in a row.</summary>
  private static void TheDebugAidFailsRunsAfterTheFirstOnesAsALostDevice()
  {
    Require(DebugDeviceLoss.CompiledIn, "The test build is a debug build, which has the aid.");
    var graphics = new ModelDevice(ModelDeviceKind.WebGpu, "Test adapter", new GraphicsAdapter(0, "Test adapter", 0, 0, true));
    string? Environment(string name, string after, string times) => name == DebugDeviceLoss.AfterEnvironmentName ? after : name == DebugDeviceLoss.TimesEnvironmentName ? times : null;

    DebugDeviceLoss.Reset();
    var oneLoss = Enumerable.Range(0, 5).Select(_ => DebugDeviceLoss.Due(graphics, name => Environment(name, "2", "1"))).ToArray();
    Require(oneLoss.SequenceEqual(new[] { false, false, true, false, false }), $"One loss after two runs; got {string.Join(", ", oneLoss)}.");

    DebugDeviceLoss.Reset();
    var twoLosses = Enumerable.Range(0, 5).Select(_ => DebugDeviceLoss.Due(graphics, name => Environment(name, "1", "2"))).ToArray();
    Require(twoLosses.SequenceEqual(new[] { false, true, true, false, false }), $"Two losses in a row after one run; got {string.Join(", ", twoLosses)}.");

    DebugDeviceLoss.Reset();
    Require(!DebugDeviceLoss.Due(ModelDevice.Cpu, name => Environment(name, "0", "1")), "A run on the CPU never fails as a lost device.");
    Require(!DebugDeviceLoss.Due(graphics, _ => null), "Without the variable nothing fails.");
    Require(ModelDeviceLoss.Is(DebugDeviceLoss.Error), "The error of the aid is the device's error, which the lanes meet.");
    DebugDeviceLoss.Reset();
  }

  /// <summary>The runtime built in release configuration never fails a run as a lost device, whatever the variables say.</summary>
  private static void AReleaseBuildIgnoresTheDebugAid()
  {
    var repositoryRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var output = ModelTestSupport.CreateTempDirectory("release-runtime");
    var project = Path.Combine(repositoryRoot, "sidecar", "Minnex.Node.Runtime", "Minnex.Node.Runtime.csproj");
    var start = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var argument in new[] { "build", project, "-c", "Release", "-o", output, "--nologo", "--no-restore" })
    {
      start.ArgumentList.Add(argument);
    }

    using (var build = System.Diagnostics.Process.Start(start)!)
    {
      var text = build.StandardOutput.ReadToEnd() + build.StandardError.ReadToEnd();
      build.WaitForExit();
      Require(build.ExitCode == 0, $"The runtime builds in release configuration: {text}");
    }

    var context = new System.Runtime.Loader.AssemblyLoadContext("release-runtime", isCollectible: true);
    try
    {
      var assembly = context.LoadFromAssemblyPath(Path.Combine(output, "Minnex.Node.Runtime.dll"));
      var aid = assembly.GetType("Minnex.Node.Runtime.DebugDeviceLoss", throwOnError: true)!;
      Require(!(bool)aid.GetProperty("CompiledIn")!.GetValue(null)!, "A release build does not have the aid.");
      var kind = assembly.GetType("Minnex.Node.Runtime.ModelDeviceKind", throwOnError: true)!;
      var deviceType = assembly.GetType("Minnex.Node.Runtime.ModelDevice", throwOnError: true)!;
      var graphics = Activator.CreateInstance(deviceType, Enum.ToObject(kind, 1), "Test adapter", null)!;
      var due = aid.GetMethod("Due", new[] { deviceType, typeof(Func<string, string?>) })!;
      Func<string, string?> environment = name => name == DebugDeviceLoss.AfterEnvironmentName ? "0" : name == DebugDeviceLoss.TimesEnvironmentName ? "5" : null;
      for (var run = 0; run < 8; run++)
      {
        Require(!(bool)due.Invoke(null, new object[] { graphics, environment })!, "A release build runs on a graphics device whatever the variables say.");
      }
    }
    finally
    {
      context.Unload();
    }
  }

  /// <summary>A photo whose step failed, and that a later try of the import's failed items did handle, is not counted under its step.</summary>
  private static void AStepFailureTheImportTriedAgainIsNoLongerCounted()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    new PipelineJobCreationService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        () => "job_step_source").Create(new PipelineJobCreationRequest(
            PipelineJobType.Import,
            "Step source",
            new[] { PipelineReferenceStages.LibraryIntakeStageId },
            JobParams: JsonDocument.Parse("{\"itemCount\":10}").RootElement.Clone()));
    Execute(database.Path, """
        UPDATE job_subtask_items
        SET state = CASE WHEN item_index IN (0, 3) THEN 'failed' ELSE 'completed' END,
            error_message = CASE WHEN item_index IN (0, 3) THEN 'The step failed.' ELSE NULL END
        WHERE job_id = 'job_step_source';
        UPDATE job_subtasks SET state = 'completed_with_errors', completed_items = 8, failed_items = 2 WHERE job_id = 'job_step_source';
        UPDATE jobs SET state = 'completed_with_errors', completed_items = 8, failed_items = 2, error_count = 2 WHERE id = 'job_step_source';
        """);

    long Counted() => ImportProblems.Read(database.Path, "job_step_source")!["stepsFailed"]!.AsArray().Sum(step => step!["items"]!.GetValue<long>());
    Require(Counted() == 2, $"Two photos failed in the step; counted {Counted()}.");

    new PipelineRerunService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        jobIdFactory: Ids("job_step_rerun")).CreateRerun(new PipelineRerunCreationRequest("job_step_source", RerunScope.Failed));
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'completed', error_message = NULL WHERE job_id = 'job_step_rerun' AND item_index = 0;");

    Require(Counted() == 1, $"The photo the rerun handled is no longer counted; counted {Counted()}.");
  }

  private static ModelRuntime GraphicsRuntime(string directory, List<InferenceSession> graphics)
  {
    var options = new ModelRuntimeOptions(directory, "webgpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromMinutes(1), 1, CpuWorkers: 1);
    var choice = new ModelDeviceChoice(new ModelDevice(ModelDeviceKind.WebGpu, "Test adapter", new GraphicsAdapter(0, "Test adapter", 0, 0, true)), Array.Empty<GraphicsAdapter>(), null);
    return new ModelRuntime(options, null, choice, GpuCheckProfile.For, null, path => Created(graphics, ModelSessions.Open(ModelDevice.Cpu, path, 1)));
  }

  private static InferenceSession Created(List<InferenceSession> sessions, InferenceSession session)
  {
    lock (sessions)
    {
      sessions.Add(session);
    }

    return session;
  }

  /// <summary>Runs the identity model on one row and returns its first value.</summary>
  private static float Identity(InferenceSession session, RunOptions options, float value)
  {
    using var input = OrtValue.CreateTensorValueFromMemory(new[] { value, 0f, 0f, 0f }, new long[] { 1, 4 });
    using var outputs = session.Run(options, new[] { "x" }, new[] { input }, new[] { "y" });
    return outputs[0].GetTensorDataAsSpan<float>()[0];
  }

  /// <summary>A finished import with three files: its extraction failed the second one with <paramref name="message"/>.</summary>
  private static string CreateFinishedJob(FingerprintRepositoryTestSupport.TestDatabase database, string jobId, string extractionSubtask, string message)
  {
    var sourceFolder = Path.Combine(database.Root, jobId);
    Directory.CreateDirectory(sourceFolder);
    using var parameters = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { sourceFolder } }));
    new PipelineJobCreationService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        () => jobId).Create(new PipelineJobCreationRequest(
            PipelineJobType.Import,
            jobId,
            new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.MetadataExtractionStageId },
            JobParams: parameters.RootElement.Clone()));
    var discovery = $"subtask_{jobId}_discovery";
    Execute(database.Path, $"""
        INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, item_index, state, error_message, created_at, completed_at)
        VALUES
          ('{discovery}:0', '{discovery}', '{jobId}', '/photos/a.jpg', '{jobId}_a', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('{discovery}:1', '{discovery}', '{jobId}', '/photos/b.jpg', '{jobId}_b', 1, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('{discovery}:2', '{discovery}', '{jobId}', '/photos/c.jpg', '{jobId}_c', 2, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('{extractionSubtask}:0', '{extractionSubtask}', '{jobId}', '/photos/a.jpg', '{jobId}_a', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
          ('{extractionSubtask}:1', '{extractionSubtask}', '{jobId}', '/photos/b.jpg', '{jobId}_b', 1, 'failed', $message, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
          ('{extractionSubtask}:2', '{extractionSubtask}', '{jobId}', '/photos/c.jpg', '{jobId}_c', 2, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z');
        UPDATE job_subtasks SET state = 'completed', total_items = 3, completed_items = 3 WHERE id = '{discovery}';
        UPDATE job_subtasks SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1 WHERE id = '{extractionSubtask}';
        UPDATE jobs SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1, error_count = 1 WHERE id = '{jobId}';
        """, ("$message", message));
    return jobId;
  }

  private static Func<string> Ids(params string[] ids)
  {
    var queue = new Queue<string>(ids);
    return () => queue.Dequeue();
  }

  private static void Execute(string databasePath, string sql, params (string Name, object Value)[] parameters)
  {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    command.ExecuteNonQuery();
  }

  private static T Scalar<T>(string databasePath, string sql) => FingerprintRepositoryTestSupport.Scalar<T>(databasePath, sql);

  private static void Require(bool condition, string message) => ModelTestSupport.Require(condition, message);
}
