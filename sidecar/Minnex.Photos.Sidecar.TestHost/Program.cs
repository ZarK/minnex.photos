using Minnex.Photos.Sidecar;

// The engine with the test modes, each from the environment the tests set: metadata tools that read the recorded
// output in MINNEX_TOOL_FIXTURE_ROOT (MINNEX_TOOL_MODE=fixture), the reference stages next to the production stages
// (MINNEX_ENABLE_REFERENCE_STAGES=1), the processing profile the engine reports (MINNEX_PROCESSING_PROFILE), and secrets
// kept in memory instead of the user's credential store (MINNEX_TEST_CREDENTIALS=memory), and the request checks with
// the app record (MINNEX_TEST_REQUEST_GUARD=1, with MINNEX_APPS_DIR in the test's folder), and a stub of food.recognize that
// answers with a contract fixture (MINNEX_TEST_FOOD_FIXTURE).
var toolMode = Environment.GetEnvironmentVariable("MINNEX_TOOL_MODE");
Func<ExternalToolSlotSource, MetadataToolAdapterSet>? metadataTools = null;
if (!string.IsNullOrWhiteSpace(toolMode))
{
  if (toolMode != "fixture")
  {
    Console.Error.WriteLine($"MINNEX_TOOL_MODE '{toolMode}' is not supported. Unset it to use the installed tools, or set it to 'fixture'.");
    return 2;
  }

  var fixtureRoot = Environment.GetEnvironmentVariable("MINNEX_TOOL_FIXTURE_ROOT");
  if (string.IsNullOrWhiteSpace(fixtureRoot) || !Directory.Exists(fixtureRoot))
  {
    Console.Error.WriteLine("MINNEX_TOOL_MODE=fixture requires MINNEX_TOOL_FIXTURE_ROOT to point at an existing fixture directory.");
    return 2;
  }

  var store = new FixtureMetadataToolStore(fixtureRoot);
  metadataTools = slotSource => new MetadataToolAdapterSet(
      new FixtureImageMetadataToolAdapter(store, slotSource),
      new FixtureVideoMetadataToolAdapter(store, slotSource));
}

SidecarComposition.Current = SidecarComposition.Production with
{
  MetadataTools = metadataTools,
  ReferenceStages = Environment.GetEnvironmentVariable("MINNEX_ENABLE_REFERENCE_STAGES") == "1",
  ProcessingProfile = Environment.GetEnvironmentVariable("MINNEX_PROCESSING_PROFILE"),
  MealReader = Environment.GetEnvironmentVariable("MINNEX_TEST_FOOD_FIXTURE") is { Length: > 0 } foodFixture ? new FixtureMealReader(foodFixture) : null,
  UseNode = Environment.GetEnvironmentVariable("MINNEX_TEST_NODE") == "1",
  RequestGuard = Environment.GetEnvironmentVariable("MINNEX_TEST_REQUEST_GUARD") == "1",
  CredentialStore = Environment.GetEnvironmentVariable("MINNEX_TEST_CREDENTIALS") == "memory" ? new MemoryCredentialStore() : null,
};

// The engine's own entry point, with the composition above.
var engine = typeof(SidecarComposition).Assembly.EntryPoint
    ?? throw new InvalidOperationException("The engine has no entry point.");
var result = engine.Invoke(null, new object[] { args });
return result switch
{
  Task<int> running => await running,
  int code => code,
  _ => 0,
};
