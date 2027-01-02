using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Node.Runtime;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage;

/// <summary>
/// Verifies #251: zero-space shared storage layout, zero-overhead local-only fast path, multi-Node compute pool
/// dispatch over 512 px / 1024 px thumbnails with byte-identical outputs, zero raw original transmission, automatic
/// failover when a remote Node drops offline, and loud refusal of mismatched ModelPin digests.
/// </summary>
internal static class ComputePoolTests
{
  public static void Run(string repoRoot)
  {
    ZeroSpaceStoragePathsResolveCleanly();
    LocalOnlyPoolHasZeroHttpSerializationOverhead();
    MultiNodePoolMatchesLocalExecutionByteForByteAndNeverSendsRawOriginals(repoRoot);
    RemoteNodeDropMidBatchFailsOverWithZeroFailedItems();
    MismatchedModelPinIsRefusedLoudly();
    MalformedPoolOutputsAreRejected();
    Console.WriteLine("Compute pool tests passed.");
  }

  private static void ZeroSpaceStoragePathsResolveCleanly()
  {
    // Windows resolves zero-space %LOCALAPPDATA%\Minnex\Services and home -> Home.
    var winEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
      ["USERPROFILE"] = @"C:\Users\owner",
      ["LOCALAPPDATA"] = @"C:\Users\owner\AppData\Local",
    };
    var winPhotos = MinnexStorage.Paths(new MinnexPathsInput
    {
      App = "photos",
      Platform = "win32",
      Home = @"C:\Users\owner",
      Env = winEnv,
    });
    Require(winPhotos.Packs.EndsWith(@"Minnex\Packs", StringComparison.Ordinal), $"Windows packs path should end with Minnex\\Packs; got {winPhotos.Packs}.");
    Require(!winPhotos.Packs.Contains(' ', StringComparison.Ordinal), $"Windows packs path must be zero-space; got {winPhotos.Packs}.");
    Require(MinnexApps.Folders.TryGetValue("home", out var homeFolder) && homeFolder == "Home",
        $"MinnexApps.Folders must map home -> Home; got {homeFolder}.");

    var winServices = Minnex.Node.Client.MinnexFolders.For("node", "win32", winEnv, @"C:\Users\owner");
    Require(winServices.Services.EndsWith(@"Minnex\Services", StringComparison.Ordinal),
        $"Windows MinnexFolders.Services must resolve %LOCALAPPDATA%\\Minnex\\Services; got {winServices.Services}.");

    // macOS resolves ~/Library/Application Support/Minnex/Packs and home app folder.
    var macPhotos = MinnexStorage.Paths(new MinnexPathsInput
    {
      App = "photos",
      Platform = "darwin",
      Home = "/Users/owner",
      Env = new Dictionary<string, string?>(),
    });
    Require(macPhotos.Packs == "/Users/owner/Library/Application Support/Minnex/Packs",
        $"macOS Packs path mismatch: {macPhotos.Packs}.");

    // OpenDataFolder creates missing Default / MinnexHome folders cleanly, and refuses missing custom Variable folders.
    var scratch = Path.Combine(Path.GetTempPath(), $"minnex-storage-251-{Guid.NewGuid():N}");
    try
    {
      var defaultDir = Path.Combine(scratch, "default-photos");
      Require(MinnexStorage.OpenDataFolder("photos", defaultDir, DataSource.Default) && Directory.Exists(defaultDir),
          "OpenDataFolder must create a missing Default folder.");

      var customMissing = Path.Combine(scratch, "missing-custom");
      var threwMissing = false;
      try
      {
        MinnexStorage.OpenDataFolder("photos", customMissing, DataSource.Variable);
      }
      catch (DataFolderException ex) when (ex.Code == "missing")
      {
        threwMissing = true;
      }

      Require(threwMissing && !Directory.Exists(customMissing),
          "OpenDataFolder must refuse a missing custom Variable folder without creating an empty folder.");
    }
    finally
    {
      if (Directory.Exists(scratch))
      {
        Directory.Delete(scratch, recursive: true);
      }
    }
  }

  private static void LocalOnlyPoolHasZeroHttpSerializationOverhead()
  {
    using var broker = new TestPoolBroker(remoteNodesEnabled: false);
    var pool = broker.CreateClient(statusCacheTtl: TimeSpan.FromSeconds(30));

    Require(!pool.IsRemotePoolActive(), "Pool with only local node enabled must report IsRemotePoolActive = false.");
    Require(broker.PoolStatusCalls == 1, $"Expected 1 /v1/pool probe; got {broker.PoolStatusCalls}.");
    Require(!pool.IsRemotePoolActive(), "Cached local-only check stays false without re-probing.");
    Require(broker.PoolStatusCalls == 1, $"Cached check must not hit HTTP again; got {broker.PoolStatusCalls}.");

    // Run a sensitivity stage batch with local-only pool attached: zero /v1/pool/analyze calls.
    using var workspace = new PoolStageWorkspace();
    var itemId = workspace.SeedPhoto("item_local_only", MakeValidJpegBytes(320, 240, 120, 80, 40), MakeValidJpegBytes(640, 480, 120, 80, 40));
    var expectedScore = 0.275;
    var stage = new DetectSensitivityStageExecutor(
        workspace.DatabasePath,
        workspace.Runtime,
        sensitivity: null,
        changes: null,
        utcNow: () => workspace.FixedTime,
        reader: _ => new SensitivityReader(
            ModelCatalog.SensitivityDetectorId,
            ModelCatalog.Find(ModelCatalog.SensitivityDetectorId).Revision,
            _ => new[] { 1f },
            (inputs, _, _) => inputs.Select(_ => expectedScore).ToArray()))
    {
      ComputePool = pool,
    };

    var results = workspace.RunBatch(stage, new[] { itemId });
    Require(results.Count == 1 && results[0].Result.Success, "Local-only stage execution must succeed.");
    Require(broker.AnalyzeCalls == 0, $"Local-only pool must make 0 /v1/pool/analyze calls; got {broker.AnalyzeCalls}.");
    Require(Math.Abs(workspace.ReadSensitivityScore(itemId)!.Value - expectedScore) < 1e-12, "Local-only score must match.");
  }

  private static void MultiNodePoolMatchesLocalExecutionByteForByteAndNeverSendsRawOriginals(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    var samplePhoto = Path.Combine(repoRoot, "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000540502.jpg");
    Require(File.Exists(samplePhoto), $"Standard corpus photo missing: {samplePhoto}");

    // Build two upright thumbnails (512 px Medium and 1024 px Large) plus a distinct raw original containing a sentinel.
    var rawOriginalSentinel = Encoding.ASCII.GetBytes("MINNEX_RAW_ORIGINAL_NEVER_TRANSMIT_SENTINEL_251");
    var originalBytes = File.ReadAllBytes(samplePhoto).Concat(rawOriginalSentinel).ToArray();
    var medium512Bytes = MakeValidJpegBytes(512, 384, 60, 130, 190);
    var large1024Bytes = MakeValidJpegBytes(1024, 768, 60, 130, 190);
    var medium512BytesB = MakeValidJpegBytes(512, 384, 190, 90, 50);
    var large1024BytesB = MakeValidJpegBytes(1024, 768, 190, 90, 50);

    // Deterministic outputs shared by local oracle and multi-Node broker to assert exact byte-for-byte persistence parity
    // across all stage tables (vectors, bounding boxes, landmarks, scores, OCR text, copy descriptors, model ids).
    var copyDim = CopyDescriptorEncoder.Dimensions;
    var expectedCopyVecA = Enumerable.Range(0, copyDim).Select(i => (float)Math.Sin(i * 0.13)).ToArray();
    var expectedCopyVecB = Enumerable.Range(0, copyDim).Select(i => (float)Math.Cos(i * 0.17)).ToArray();
    var expectedSensitivityA = 0.1425;
    var expectedSensitivityB = 0.8125;
    var expectedOcrTextA = "HARBOR FERRY\nDEPARTURE 08:30";
    var expectedOcrTextB = "MOUNTAIN TRAIL 4 KM";
    var expectedVisualDim = ModelCatalog.Find(ModelCatalog.DefaultImageModelId).EmbeddingDimension ?? 768;
    var expectedVisualA = Enumerable.Range(0, expectedVisualDim).Select(i => (float)Math.Sin((i + 1) * 0.05)).ToArray();
    var expectedVisualB = Enumerable.Range(0, expectedVisualDim).Select(i => (float)Math.Cos((i + 1) * 0.07)).ToArray();
    var expectedFaceVec = Enumerable.Range(0, 512).Select(i => (float)Math.Sin((i + 3) * 0.09)).ToArray();
    var expectedPetVec = Enumerable.Range(0, 384).Select(i => (float)Math.Cos((i + 2) * 0.11)).ToArray();

    using var broker = new TestPoolBroker(remoteNodesEnabled: true)
    {
      SentinelBytes = rawOriginalSentinel,
      ComputeItemOutputs = (item, stages, nodeId) =>
      {
        var isA = item.Id.EndsWith("_a", StringComparison.Ordinal);
        var outputs = new JsonObject();
        foreach (var stage in stages)
        {
          switch (stage)
          {
            case "visual":
              outputs["visual"] = new JsonObject
              {
                ["embedding"] = new JsonObject
                {
                  ["vectors"] = new JsonArray(new JsonArray((isA ? expectedVisualA : expectedVisualB).Select(v => (JsonNode?)JsonValue.Create(v)).ToArray())),
                  ["dims"] = expectedVisualDim,
                },
              };
              break;
            case "sensitivity":
              outputs["sensitivity"] = new JsonObject { ["score"] = isA ? expectedSensitivityA : expectedSensitivityB };
              break;
            case "copy":
              outputs["copy"] = new JsonObject
              {
                ["descriptor"] = new JsonArray((isA ? expectedCopyVecA : expectedCopyVecB).Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                ["dims"] = copyDim,
              };
              break;
            case "faces":
              outputs["faces"] = new JsonObject
              {
                ["results"] = new JsonArray(new JsonObject
                {
                  ["faces"] = new JsonArray(new JsonObject
                  {
                    ["normalizedBox"] = new JsonArray(0.5, 0.4, 0.2, 0.25),
                    ["normalizedLandmarks"] = new JsonArray(0.45, 0.36, 0.55, 0.36, 0.50, 0.42, 0.46, 0.47, 0.54, 0.47),
                    ["score"] = 0.985,
                    ["vector"] = new JsonArray(expectedFaceVec.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                  }),
                }),
              };
              break;
            case "pets":
              outputs["pets"] = new JsonObject
              {
                ["animals"] = new JsonArray(new JsonObject
                {
                  ["species"] = isA ? "cat" : "dog",
                  ["score"] = 0.93,
                  ["box"] = new JsonObject { ["x"] = 120.0, ["y"] = 140.0, ["width"] = 240.0, ["height"] = 220.0 },
                  ["embedding"] = new JsonArray(expectedPetVec.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                }),
                ["persons"] = new JsonArray(),
              };
              break;
            case "ocr":
              outputs["ocr"] = new JsonObject
              {
                ["results"] = new JsonArray(new JsonObject
                {
                  ["text"] = isA ? expectedOcrTextA : expectedOcrTextB,
                  ["angle"] = 0.0,
                  ["lines"] = new JsonArray(
                      (isA ? expectedOcrTextA : expectedOcrTextB).Split('\n')
                          .Select(line => (JsonNode?)new JsonObject { ["text"] = line, ["score"] = 0.97 }).ToArray()),
                }),
              };
              break;
          }
        }

        return outputs;
      },
    };

    using var localWs = new PoolStageWorkspace();
    using var poolWs = new PoolStageWorkspace();
    var idA = localWs.SeedPhoto("item_a", medium512Bytes, large1024Bytes, originalBytes, showsAnimal: true);
    var idB = localWs.SeedPhoto("item_b", medium512BytesB, large1024BytesB, originalBytes, showsAnimal: true);
    poolWs.SeedPhoto("item_a", medium512Bytes, large1024Bytes, originalBytes, showsAnimal: true);
    poolWs.SeedPhoto("item_b", medium512BytesB, large1024BytesB, originalBytes, showsAnimal: true);

    var pool = broker.CreateClient();
    Require(pool.IsRemotePoolActive(), "Pool with enabled remote peers must report IsRemotePoolActive = true.");

    // 1. Copy descriptors (Medium 512 px): local vs pool byte-identical int8 BLOBs.
    var localCopy = new StoreCopyDescriptorsStageExecutor(
        localWs.DatabasePath,
        new FixedCopyDescriptorEncoder(new[] { expectedCopyVecA, expectedCopyVecB }),
        () => localWs.FixedTime);
    var poolCopy = new StoreCopyDescriptorsStageExecutor(
        poolWs.DatabasePath,
        new ThrowingCopyDescriptorEncoder(),
        () => poolWs.FixedTime)
    {
      ComputePool = pool,
    };
    Require(localWs.RunBatch(localCopy, new[] { idA, idB }).All(r => r.Result.Success), "Local copy stage succeeded.");
    Require(poolWs.RunBatch(poolCopy, new[] { idA, idB }).All(r => r.Result.Success), "Pool copy stage succeeded.");
    Require(localWs.ReadCopyDescriptorBlob(idA).SequenceEqual(poolWs.ReadCopyDescriptorBlob(idA)), "Copy descriptor BLOB A must be byte-identical.");
    Require(localWs.ReadCopyDescriptorBlob(idB).SequenceEqual(poolWs.ReadCopyDescriptorBlob(idB)), "Copy descriptor BLOB B must be byte-identical.");

    // 2. Sensitivity detector (Medium 512 px): local vs pool byte-identical scores & revisions.
    var sensRev = ModelCatalog.Find(ModelCatalog.SensitivityDetectorId).Revision;
    var localSens = new DetectSensitivityStageExecutor(
        localWs.DatabasePath,
        localWs.Runtime,
        null,
        null,
        () => localWs.FixedTime,
        _ => new SensitivityReader(ModelCatalog.SensitivityDetectorId, sensRev, _ => new[] { 1f }, (_, _, _) => new[] { expectedSensitivityA, expectedSensitivityB }));
    var poolSens = new DetectSensitivityStageExecutor(
        poolWs.DatabasePath,
        poolWs.Runtime,
        null,
        null,
        () => poolWs.FixedTime,
        _ => throw new InvalidOperationException("Pool path must not open local sensitivity model when pool succeeds."))
    {
      ComputePool = pool,
    };
    Require(localWs.RunBatch(localSens, new[] { idA, idB }).All(r => r.Result.Success), "Local sensitivity stage succeeded.");
    Require(poolWs.RunBatch(poolSens, new[] { idA, idB }).All(r => r.Result.Success), "Pool sensitivity stage succeeded.");
    Require(localWs.ReadSensitivityScore(idA) == poolWs.ReadSensitivityScore(idA), "Sensitivity score A must be identical.");
    Require(localWs.ReadSensitivityScore(idB) == poolWs.ReadSensitivityScore(idB), "Sensitivity score B must be identical.");

    // 3. Visual embeddings (Medium 512 px): pool stores exact quantized SigLIP vector & local sharpness.
    var poolEmbed = new EmbedImageStageExecutor(poolWs.DatabasePath, poolWs.Runtime, null, null, () => poolWs.FixedTime)
    {
      ComputePool = pool,
    };
    Require(poolWs.RunBatch(poolEmbed, new[] { idA, idB }).All(r => r.Result.Success), "Pool embed_image stage succeeded.");
    Require(poolWs.ReadImageEmbeddingBlob(idA).SequenceEqual(AsBytes(EmbeddingVectors.Quantize(expectedVisualA))), "Visual embedding BLOB A must match EmbeddingVectors.Quantize byte-for-byte.");
    Require(poolWs.ReadImageEmbeddingBlob(idB).SequenceEqual(AsBytes(EmbeddingVectors.Quantize(expectedVisualB))), "Visual embedding BLOB B must match EmbeddingVectors.Quantize byte-for-byte.");

    // 4. OCR (Large 1024 px): local vs pool exact text, angle, engine, engine_version, languages.
    var expectedEngineVersion = string.Join(' ', new[] { ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId }.Select(id =>
    {
      var def = ModelCatalog.Find(id);
      return def.Revision is { } rev ? $"{def.Id}@{rev[..Math.Min(12, rev.Length)]}" : def.Id;
    })) + " " + PpOcrTextReader.RulesVersion;
    var localOcr = new ReadTextStageExecutor(
        localWs.DatabasePath,
        localWs.Runtime,
        null,
        () => localWs.FixedTime,
        _ => new TextReaderOpening(new FixedTextReader(expectedEngineVersion, expectedOcrTextA, expectedOcrTextB), null));
    var poolOcr = new ReadTextStageExecutor(
        poolWs.DatabasePath,
        poolWs.Runtime,
        null,
        () => poolWs.FixedTime,
        _ => throw new InvalidOperationException("Pool path must not open local OCR reader when pool succeeds."))
    {
      ComputePool = pool,
    };
    Require(localWs.RunBatch(localOcr, new[] { idA, idB }).All(r => r.Result.Success), "Local read_text stage succeeded.");
    Require(poolWs.RunBatch(poolOcr, new[] { idA, idB }).All(r => r.Result.Success), "Pool read_text stage succeeded.");
    Require(localWs.ReadOcrRow(idA) == poolWs.ReadOcrRow(idA), $"OCR row A mismatch: local={localWs.ReadOcrRow(idA)} vs pool={poolWs.ReadOcrRow(idA)}.");
    Require(localWs.ReadOcrRow(idB) == poolWs.ReadOcrRow(idB), $"OCR row B mismatch: local={localWs.ReadOcrRow(idB)} vs pool={poolWs.ReadOcrRow(idB)}.");

    // 5. Faces (Large 1024 px) & Pets (Large 1024 px) via pool.
    var poolFaces = new DetectFacesStageExecutor(poolWs.DatabasePath, poolWs.Runtime, () => poolWs.FixedTime) { ComputePool = pool };
    Require(poolWs.RunBatch(poolFaces, new[] { idA, idB }).All(r => r.Result.Success), "Pool detect_faces stage succeeded.");
    Require(poolWs.CountRows("faces WHERE kind = 'person'") == 2, "Pool detect_faces stored 2 person faces.");
    Require(poolWs.ReadFaceEmbeddingBlob(idA, "person").SequenceEqual(FaceRecords.EmbeddingBlob(FaceEmbedder.Quantize(expectedFaceVec))),
        "Pool face embedding BLOB must match FaceRecords.EmbeddingBlob byte-for-byte.");

    var poolPets = new DetectPetsStageExecutor(poolWs.DatabasePath, poolWs.Runtime, () => poolWs.FixedTime) { ComputePool = pool };
    Require(poolWs.RunBatch(poolPets, new[] { idA, idB }).All(r => r.Result.Success), "Pool detect_pets stage succeeded.");
    Require(poolWs.CountRows("faces WHERE kind = 'animal'") == 2, "Pool detect_pets stored 2 animal detections.");
    var expectedPetQuantized = new sbyte[PetSchema.EmbeddingValues];
    Int8EmbeddingSet.Quantize(expectedPetVec, expectedPetQuantized);
    Require(poolWs.ReadFaceEmbeddingBlob(idA, "animal").SequenceEqual(FaceRecords.EmbeddingBlob(expectedPetQuantized)),
        "Pool animal embedding BLOB must match Int8EmbeddingSet.Quantize byte-for-byte.");

    // Verify multi-Node distribution and strict thumbnail-only transport (NFR-25).
    Require(!broker.SawRawOriginalSentinel, "Raw original file sentinel bytes must NEVER be transmitted to remote Nodes.");
    Require(broker.DispatchedNodes.Contains("gpu-node-1") && broker.DispatchedNodes.Contains("gpu-node-2"),
        $"Batches must fan out across both enabled remote nodes; saw [{string.Join(", ", broker.DispatchedNodes)}].");
    Require(broker.AnalyzeCalls == 6, $"Expected 6 /v1/pool/analyze batch calls across the 6 stages; got {broker.AnalyzeCalls}.");
  }

  private static void RemoteNodeDropMidBatchFailsOverWithZeroFailedItems()
  {
    var mediumBytes = MakeValidJpegBytes(512, 384, 80, 140, 90);
    var largeBytes = MakeValidJpegBytes(1024, 768, 80, 140, 90);
    var copyDim = CopyDescriptorEncoder.Dimensions;
    var expectedVec = Enumerable.Range(0, copyDim).Select(i => (float)Math.Sin(i * 0.21)).ToArray();

    // Case 1: One remote Node drops mid-batch; broker requeues unfinished items onto surviving Node -> 0 failed items.
    using (var broker = new TestPoolBroker(remoteNodesEnabled: true)
    {
      SimulateSinglePeerDropFailover = true,
      ComputeItemOutputs = (_, _, _) => new JsonObject
      {
        ["copy"] = new JsonObject
        {
          ["descriptor"] = new JsonArray(expectedVec.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
          ["dims"] = copyDim,
        },
      },
    })
    {
      var pool = broker.CreateClient();
      var outcome = pool.TryAnalyzeBatch(
          new[] { new PoolAnalyzeItem("p1", mediumBytes), new PoolAnalyzeItem("p2", mediumBytes) },
          new[] { "copy" },
          "background",
          CancellationToken.None);
      Require(!outcome.FallbackToLocal && outcome.Batch is not null, "Single peer drop should complete via surviving pool peer.");
      var batch = outcome.Batch!;
      Require(batch.FailoverRequeues >= 1, $"Expected failoverRequeues >= 1; got {batch.FailoverRequeues}.");
      Require(batch.Results.Count == 2, $"Expected 2 completed items after failover; got {batch.Results.Count}.");
    }

    // Case 2: Entire remote pool goes offline mid-import (HTTP 503) -> stage automatically falls back to local in-process runtime with 0 failed items!
    using (var offlineBroker = new TestPoolBroker(remoteNodesEnabled: true) { ForceAnalyzeStatus = 503 })
    using (var workspace = new PoolStageWorkspace())
    {
      var itemId = workspace.SeedPhoto("item_failover", mediumBytes, largeBytes);
      var stage = new StoreCopyDescriptorsStageExecutor(
          workspace.DatabasePath,
          new FixedCopyDescriptorEncoder(new[] { expectedVec }),
          () => workspace.FixedTime)
      {
        ComputePool = offlineBroker.CreateClient(),
      };
      var results = workspace.RunBatch(stage, new[] { itemId });
      Require(results.Count == 1 && results[0].Result.Success,
          "When remote pool returns 503 mid-run, stage must fall back to local in-process execution with 0 failed items.");
      Require(workspace.ReadCopyDescriptorBlob(itemId).SequenceEqual(AsBytes(ImageEmbeddingMath.Quantize(expectedVec))),
          "Local fallback must persist the exact expected descriptor.");
    }
  }

  private static void MismatchedModelPinIsRefusedLoudly()
  {
    var mediumBytes = MakeValidJpegBytes(512, 384, 50, 70, 90);
    var largeBytes = MakeValidJpegBytes(1024, 768, 50, 70, 90);

    // Case A: Remote Node rejects request with HTTP 409 model_mismatch -> loud failure, zero persisted vectors, NO silent local fallback.
    using (var mismatchBroker = new TestPoolBroker(remoteNodesEnabled: true) { ForceModelMismatch409 = true })
    using (var workspace = new PoolStageWorkspace())
    {
      var itemId = workspace.SeedPhoto("item_pin_409", mediumBytes, largeBytes);
      var copyStage = new StoreCopyDescriptorsStageExecutor(
          workspace.DatabasePath,
          new FixedCopyDescriptorEncoder(new[] { new float[CopyDescriptorEncoder.Dimensions] }),
          () => workspace.FixedTime)
      {
        ComputePool = mismatchBroker.CreateClient(),
      };
      var copyResults = workspace.RunBatch(copyStage, new[] { itemId });
      Require(copyResults.Count == 1 && !copyResults[0].Result.Success,
          "HTTP 409 model_mismatch must fail the stage loudly rather than falling back or coercing to success.");
      Require(workspace.CountRows("copy_descriptors") == 0,
          "No copy descriptor may be persisted after a ModelPin mismatch.");

      var embedStage = new EmbedImageStageExecutor(workspace.DatabasePath, workspace.Runtime, null, null, () => workspace.FixedTime)
      {
        ComputePool = mismatchBroker.CreateClient(),
      };
      var embedResults = workspace.RunBatch(embedStage, new[] { itemId });
      Require(embedResults.Count == 1 && !embedResults[0].Result.Success,
          "embed_image must fail loudly on HTTP 409 model_mismatch.");
      Require(workspace.CountRows("image_embeddings") == 0,
          "No image embedding may be persisted after a ModelPin mismatch.");
    }

    // Case B: Rogue remote Node returns HTTP 200 with a tampered model SHA-256 digest -> client VerifyResponseModels refuses loudly!
    using (var rogueBroker = new TestPoolBroker(remoteNodesEnabled: true)
    {
      TamperReturnedModelDigest = new string('f', 64),
      ComputeItemOutputs = (_, _, _) => new JsonObject
      {
        ["sensitivity"] = new JsonObject { ["score"] = 0.5 },
      },
    })
    using (var workspace = new PoolStageWorkspace())
    {
      var itemId = workspace.SeedPhoto("item_pin_200", mediumBytes, largeBytes);
      var sensStage = new DetectSensitivityStageExecutor(
          workspace.DatabasePath,
          workspace.Runtime,
          null,
          null,
          () => workspace.FixedTime,
          _ => new SensitivityReader(ModelCatalog.SensitivityDetectorId, "rev", _ => new[] { 1f }, (_, _, _) => new[] { 0.1 }))
      {
        ComputePool = rogueBroker.CreateClient(),
      };
      var results = workspace.RunBatch(sensStage, new[] { itemId });
      Require(results.Count == 1 && !results[0].Result.Success,
          "A spoofed HTTP 200 response with mismatched model SHA-256 must be refused loudly.");
      Require(workspace.CountRows("sensitivity_detector_readings") == 0,
          "No sensitivity reading may be stored when response model digest disagrees with pinned SHA-256.");
    }
  }

  private static void MalformedPoolOutputsAreRejected()
  {
    var picture = new FacePicture(64, 64, new byte[64 * 64 * 3]);

    // Missing score / non-numeric box / missing landmarks in faces must return null instead of zeroing fields.
    var badFaces = new JsonObject
    {
      ["faces"] = new JsonObject
      {
        ["faces"] = new JsonArray(new JsonObject
        {
          ["normalizedBox"] = new JsonArray(0.5, 0.5, 0.2, 0.2),
          ["vector"] = new JsonArray(0.1f, 0.2f),
        }),
      },
    };
    Require(PoolOutputParser.ReadFaces(badFaces, picture, 1.0) is null,
        "Malformed face entry missing landmarks and score must return null.");

    // Unknown pet species or wrong embedding dimension must return null instead of coercing to cat.
    var badPets = new JsonObject
    {
      ["pets"] = new JsonObject
      {
        ["animals"] = new JsonArray(new JsonObject
        {
          ["species"] = "iguana",
          ["score"] = 0.9,
          ["box"] = new JsonObject { ["x"] = 10, ["y"] = 10, ["width"] = 50, ["height"] = 50 },
          ["embedding"] = new JsonArray(Enumerable.Range(0, PetSchema.EmbeddingValues).Select(_ => (JsonNode?)JsonValue.Create(0.1f)).ToArray()),
        }),
      },
    };
    Require(PoolOutputParser.ReadPets(badPets) is null,
        "Unknown pet species must be rejected rather than coerced to cat.");

    // OCR payload with neither lines nor text must return null instead of persisting empty OCR as current.
    var badOcr = new JsonObject
    {
      ["ocr"] = new JsonObject { ["unexpected"] = true },
    };
    Require(PoolOutputParser.ReadOcr(badOcr) is null,
        "Malformed OCR payload with neither lines nor text must return null.");
  }

  private static byte[] MakeValidJpegBytes(int width, int height, byte r, byte g, byte b)
  {
    LibvipsRuntime.EnsureConfigured();
    var rgb = new byte[width * height * 3];
    for (var i = 0; i < rgb.Length; i += 3)
    {
      rgb[i] = r;
      rgb[i + 1] = g;
      rgb[i + 2] = b;
    }

    using var image = NetVips.Image.NewFromMemory(rgb, width, height, 3, NetVips.Enums.BandFormat.Uchar);
    return image.JpegsaveBuffer(q: 90);
  }

  private static byte[] AsBytes(sbyte[] values) =>
      MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class FixedCopyDescriptorEncoder(float[][] vectors) : ICopyDescriptorEncoder
  {
    public string ModelId => ModelCatalog.CopyNceId;
    public string? Unavailable => null;
    public void PrepareSession() { }
    public void EnsureReady(CancellationToken cancellationToken) { }
    public float[][] Describe(IReadOnlyList<RgbPixels> pictures, ModelWorkPriority priority, CancellationToken cancellationToken) =>
        vectors.Take(pictures.Count).ToArray();
  }

  private sealed class ThrowingCopyDescriptorEncoder : ICopyDescriptorEncoder
  {
    public string ModelId => ModelCatalog.CopyNceId;
    public string? Unavailable => null;
    public void PrepareSession() { }
    public void EnsureReady(CancellationToken cancellationToken) => throw new InvalidOperationException("Local copy encoder must not run when remote pool succeeds.");
    public float[][] Describe(IReadOnlyList<RgbPixels> pictures, ModelWorkPriority priority, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Local copy encoder must not run when remote pool succeeds.");
  }

  private sealed class FixedTextReader(string engineVersion, string textA, string textB) : ITextReader
  {
    public string Engine => PpOcrTextReader.EngineName;
    public string EngineVersion => engineVersion;
    public string LanguageTag => PpOcrTextReader.Languages;
    public int MaxImageDimension => PpOcrTextReader.MaxDimension;
    public TextRecognition Recognize(BgrPixels picture, CancellationToken cancellationToken)
    {
      // Item A has BGR = (190, 130, 60) -> B > R; Item B has BGR = (50, 90, 190) -> R > B.
      var isA = picture.Data.Length >= 3 && picture.Data[0] > picture.Data[2];
      var text = isA ? textA : textB;
      return new TextRecognition(text.Split('\n'), 0.0);
    }

    public void Dispose() { }
  }

  /// <summary>Minimal isolated library workspace with real SQLite schema and real upright thumbnail tiers.</summary>
  private sealed class PoolStageWorkspace : IDisposable
  {
    private readonly ThumbnailTestSupport.TestDatabase database;

    public string Root => database.Root;
    public string DatabasePath => database.Path;
    public ModelRuntime Runtime { get; }
    public DateTimeOffset FixedTime { get; } = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    public PoolStageWorkspace()
    {
      database = ThumbnailTestSupport.CreateDatabase();
      AiTestSupport.Execute(
          database.Path,
          "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'test', '2026-01-01T00:00:00Z');");
      Directory.CreateDirectory(Path.Combine(Root, "tiers"));
      Directory.CreateDirectory(Path.Combine(Root, "photos"));
      Runtime = AiTestSupport.RuntimeWithoutModels(Root);
    }

    public string SeedPhoto(string minnexItemId, byte[] medium512, byte[] large1024, byte[]? rawOriginal = null, bool showsAnimal = false)
    {
      var mediumPath = Path.Combine(Root, "tiers", $"{minnexItemId}_medium.jpg");
      var largePath = Path.Combine(Root, "tiers", $"{minnexItemId}_large.jpg");
      File.WriteAllBytes(mediumPath, medium512);
      File.WriteAllBytes(largePath, large1024);
      if (rawOriginal is not null)
      {
        File.WriteAllBytes(Path.Combine(Root, "photos", $"{minnexItemId}.jpg"), rawOriginal);
      }

      AiTestSupport.AddItem(DatabasePath, Root, minnexItemId, mediumPath);
      AiTestSupport.AddTier(DatabasePath, minnexItemId, ThumbnailTiers.Large, largePath);
      if (showsAnimal)
      {
        AiTestSupport.Execute(
            DatabasePath,
            "INSERT OR IGNORE INTO item_species (minnex_item_id, species) VALUES ($id, 'cat');",
            ("$id", minnexItemId));
      }

      return minnexItemId;
    }

    public IReadOnlyList<StageItemResult> RunBatch(IBatchStageExecutor executor, IReadOnlyList<string> minnexItemIds)
    {
      using var lane = executor.OpenLane(new StageLaneContext(
          DatabasePath,
          "job_test",
          $"subtask_{executor.StageId.Value}",
          executor.StageId,
          PipelineExecutionClass.StreamingItemWorker,
          AiTestSupport.NoJobParams,
          0,
          (_, _) => { }));
      var workItems = minnexItemIds.Select((id, i) => new PipelineWorkItem($"wi_{i}", i, null, null, id)).ToArray();
      var commit = lane.ExecuteBatch(workItems, CancellationToken.None);
      using var connection = PipelineSqlite.OpenReadWrite(DatabasePath);
      using var tx = connection.BeginTransaction();
      using var cmd = connection.CreateCommand();
      cmd.Transaction = tx;
      var results = commit(cmd);
      tx.Commit();
      return results;
    }

    public double? ReadSensitivityScore(string minnexItemId)
    {
      using var connection = PipelineSqlite.OpenRead(DatabasePath);
      using var cmd = connection.CreateCommand();
      cmd.CommandText = "SELECT score FROM sensitivity_detector_readings WHERE minnex_item_id = $id;";
      cmd.Parameters.AddWithValue("$id", minnexItemId);
      var raw = cmd.ExecuteScalar();
      return raw is null or DBNull ? null : Convert.ToDouble(raw, CultureInfo.InvariantCulture);
    }

    public byte[] ReadCopyDescriptorBlob(string minnexItemId)
    {
      using var connection = PipelineSqlite.OpenRead(DatabasePath);
      using var cmd = connection.CreateCommand();
      cmd.CommandText = "SELECT descriptor FROM copy_descriptors WHERE minnex_item_id = $id;";
      cmd.Parameters.AddWithValue("$id", minnexItemId);
      return (byte[])cmd.ExecuteScalar()!;
    }

    public byte[] ReadImageEmbeddingBlob(string minnexItemId)
    {
      using var connection = PipelineSqlite.OpenRead(DatabasePath);
      using var cmd = connection.CreateCommand();
      cmd.CommandText = "SELECT embedding FROM image_embeddings WHERE minnex_item_id = $id;";
      cmd.Parameters.AddWithValue("$id", minnexItemId);
      return (byte[])cmd.ExecuteScalar()!;
    }

    public byte[] ReadFaceEmbeddingBlob(string minnexItemId, string kind)
    {
      using var connection = PipelineSqlite.OpenRead(DatabasePath);
      using var cmd = connection.CreateCommand();
      cmd.CommandText = "SELECT e.vector FROM faces AS f JOIN face_embeddings AS e ON e.face_ordinal = f.ordinal WHERE f.minnex_item_id = $id AND f.kind = $kind LIMIT 1;";
      cmd.Parameters.AddWithValue("$id", minnexItemId);
      cmd.Parameters.AddWithValue("$kind", kind);
      return (byte[])cmd.ExecuteScalar()!;
    }

    public string ReadOcrRow(string minnexItemId)
    {
      using var connection = PipelineSqlite.OpenRead(DatabasePath);
      using var cmd = connection.CreateCommand();
      cmd.CommandText = "SELECT COALESCE(ocr_text,'') || '|' || COALESCE(ocr_angle,'') || '|' || engine || '|' || engine_version || '|' || languages FROM text_in_photos WHERE minnex_item_id = $id;";
      cmd.Parameters.AddWithValue("$id", minnexItemId);
      return (string)cmd.ExecuteScalar()!;
    }

    public long CountRows(string tableAndWhere)
    {
      using var connection = PipelineSqlite.OpenRead(DatabasePath);
      using var cmd = connection.CreateCommand();
      cmd.CommandText = $"SELECT COUNT(*) FROM {tableAndWhere};";
      return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
      Runtime.Dispose();
      database.Dispose();
    }
  }

  /// <summary>Real loopback HTTP multi-Node test broker speaking <c>GET /v1/pool</c> and <c>POST /v1/pool/analyze</c>.</summary>
  private sealed class TestPoolBroker : IDisposable
  {
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;
    private readonly bool remoteNodesEnabled;
    private int statusCalls;
    private int analyzeCalls;

    public TestPoolBroker(bool remoteNodesEnabled)
    {
      this.remoteNodesEnabled = remoteNodesEnabled;
      using var sock = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
      sock.Start();
      var port = ((IPEndPoint)sock.LocalEndpoint).Port;
      sock.Stop();
      BaseUrl = new Uri($"http://127.0.0.1:{port}/");
      listener.Prefixes.Add(BaseUrl.ToString());
      listener.Start();
      loop = Task.Run(() => ServeAsync(cts.Token));
    }

    public Uri BaseUrl { get; }
    public int PoolStatusCalls => Volatile.Read(ref statusCalls);
    public int AnalyzeCalls => Volatile.Read(ref analyzeCalls);
    public byte[]? SentinelBytes { get; init; }
    public bool SawRawOriginalSentinel { get; private set; }
    public HashSet<string> DispatchedNodes { get; } = new(StringComparer.Ordinal);
    public bool SimulateSinglePeerDropFailover { get; init; }
    public int? ForceAnalyzeStatus { get; init; }
    public bool ForceModelMismatch409 { get; init; }
    public string? TamperReturnedModelDigest { get; init; }
    public Func<PoolAnalyzeItem, IReadOnlyList<string>, string, JsonObject>? ComputeItemOutputs { get; init; }

    public NodeComputePool CreateClient(TimeSpan? statusCacheTtl = null) =>
        new(_ => Task.FromResult<NodeEndpoint?>(NodeEndpoint.ForUrl(BaseUrl, "test-token")), statusCacheTtl: statusCacheTtl ?? TimeSpan.FromSeconds(5));

    private async Task ServeAsync(CancellationToken ct)
    {
      while (!ct.IsCancellationRequested)
      {
        HttpListenerContext ctx;
        try
        {
          ctx = await listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
          break;
        }

        try
        {
          await HandleAsync(ctx).ConfigureAwait(false);
        }
        catch
        {
          try
          {
            ctx.Response.StatusCode = 500;
            ctx.Response.Close();
          }
          catch
          {
          }
        }
      }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
      var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
      if (ctx.Request.HttpMethod == "GET" && path == "/v1/pool")
      {
        Interlocked.Increment(ref statusCalls);
        var nodes = new JsonArray
        {
          new JsonObject { ["id"] = "local", ["isLocal"] = true, ["computerName"] = "This computer", ["enabled"] = true, ["online"] = true, ["state"] = "idle" },
        };
        if (remoteNodesEnabled)
        {
          nodes.Add(new JsonObject { ["id"] = "gpu-node-1", ["isLocal"] = false, ["computerName"] = "workstation-a.example", ["enabled"] = true, ["online"] = true, ["state"] = "idle" });
          nodes.Add(new JsonObject { ["id"] = "gpu-node-2", ["isLocal"] = false, ["computerName"] = "workstation-b.example", ["enabled"] = true, ["online"] = true, ["state"] = "idle" });
        }

        await WriteJsonAsync(ctx.Response, 200, new JsonObject
        {
          ["localNodeId"] = "local",
          ["allowRemoteCompute"] = remoteNodesEnabled,
          ["nodes"] = nodes,
        }).ConfigureAwait(false);
        return;
      }

      if (ctx.Request.HttpMethod == "POST" && path == "/v1/pool/analyze")
      {
        Interlocked.Increment(ref analyzeCalls);
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var rawText = await reader.ReadToEndAsync().ConfigureAwait(false);

        if (ForceModelMismatch409)
        {
          await WriteJsonAsync(ctx.Response, 409, new JsonObject
          {
            ["error"] = new JsonObject
            {
              ["code"] = "model_mismatch",
              ["message"] = "Remote node digest does not match pinned ModelPin sha256.",
            },
          }).ConfigureAwait(false);
          return;
        }

        if (ForceAnalyzeStatus is { } forcedStatus)
        {
          await WriteJsonAsync(ctx.Response, forcedStatus, new JsonObject
          {
            ["error"] = new JsonObject
            {
              ["code"] = "pool_unavailable",
              ["message"] = "All remote nodes are offline.",
            },
          }).ConfigureAwait(false);
          return;
        }

        var body = JsonNode.Parse(rawText)!.AsObject();
        var stages = body["stages"]!.AsArray().Select(s => s!.GetValue<string>()).ToArray();
        var itemsArr = body["items"]!.AsArray();
        var pins = NodeComputePool.BuildModelPins(stages);

        var results = new JsonArray();
        var itemsByNode = new Dictionary<string, int>(StringComparer.Ordinal);
        var failoverRequeues = 0;
        var peerIds = new[] { "gpu-node-1", "gpu-node-2" };

        for (var i = 0; i < itemsArr.Count; i++)
        {
          var itemObj = itemsArr[i]!.AsObject();
          var id = itemObj["id"]!.GetValue<string>();
          var medBytes = Convert.FromBase64String(itemObj["medium512"]!.GetValue<string>());
          var largeBytes = itemObj["large1024"] is JsonValue lv ? Convert.FromBase64String(lv.GetValue<string>()) : null;

          if (SentinelBytes is { Length: > 0 } sentinel
              && (ContainsSequence(medBytes, sentinel) || (largeBytes is not null && ContainsSequence(largeBytes, sentinel))))
          {
            SawRawOriginalSentinel = true;
          }

          var assigned = peerIds[i % peerIds.Length];
          if (SimulateSinglePeerDropFailover && assigned == "gpu-node-1")
          {
            // Simulate gpu-node-1 disconnecting mid-batch and requeueing to gpu-node-2.
            failoverRequeues++;
            assigned = "gpu-node-2";
          }

          lock (DispatchedNodes)
          {
            DispatchedNodes.Add(assigned);
          }

          itemsByNode[assigned] = itemsByNode.GetValueOrDefault(assigned) + 1;
          var parsedItem = new PoolAnalyzeItem(id, medBytes, largeBytes);
          var outputs = ComputeItemOutputs?.Invoke(parsedItem, stages, assigned) ?? new JsonObject();
          results.Add(new JsonObject { ["id"] = id, ["outputs"] = outputs });
        }

        var modelsArr = new JsonArray();
        foreach (var (_, pin) in pins)
        {
          modelsArr.Add(new JsonObject
          {
            ["id"] = pin.Id,
            ["version"] = "1.0",
            ["sha256"] = TamperReturnedModelDigest ?? pin.Sha256,
          });
        }

        var byNodeJson = new JsonObject();
        foreach (var (nodeId, count) in itemsByNode)
        {
          byNodeJson[nodeId] = count;
        }

        await WriteJsonAsync(ctx.Response, 200, new JsonObject
        {
          ["results"] = results,
          ["models"] = modelsArr,
          ["itemsByNode"] = byNodeJson,
          ["failoverRequeues"] = failoverRequeues,
        }).ConfigureAwait(false);
        return;
      }

      ctx.Response.StatusCode = 404;
      ctx.Response.Close();
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    private static async Task WriteJsonAsync(HttpListenerResponse response, int status, JsonObject payload)
    {
      var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
      response.StatusCode = status;
      response.ContentType = "application/json";
      response.ContentLength64 = bytes.Length;
      await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
      response.Close();
    }

    public void Dispose()
    {
      cts.Cancel();
      try
      {
        listener.Stop();
        listener.Close();
      }
      catch
      {
      }

      try
      {
        loop.Wait(TimeSpan.FromSeconds(2));
      }
      catch
      {
      }

      cts.Dispose();
    }
  }
}
