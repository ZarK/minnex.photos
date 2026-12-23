namespace Minnex.Photos.Sidecar;

/// <summary>
/// The parts the engine is put together with. The app runs the production parts; a test host sets its own before it
/// starts the engine: metadata tools that read recorded output, the reference stages next to the production stages,
/// and the name of its processing profile, which the engine reports.
/// </summary>
public sealed record SidecarComposition
{
  /// <summary>The production parts: the installed metadata tools and the production stages only.</summary>
  public static SidecarComposition Production { get; } = new();

  /// <summary>The parts the engine starts with.</summary>
  public static SidecarComposition Current { get; set; } = Production;

  /// <summary>The metadata tools for a slot source, or null for the installed tools.</summary>
  public Func<ExternalToolSlotSource, MetadataToolAdapterSet>? MetadataTools { get; init; }

  /// <summary>Whether the reference stages run next to the production stages.</summary>
  public bool ReferenceStages { get; init; }

  /// <summary>The processing profile the engine reports, or null for the app's own.</summary>
  public string? ProcessingProfile { get; init; }

  /// <summary>
  /// Whether the engine checks each request and publishes itself in the app record with the token of this launch. A test
  /// host turns it off for tests about other things, so that it never takes the place of the user's app.
  /// </summary>
  public bool RequestGuard { get; init; } = true;

  /// <summary>Whether the engine reaches Minnex.Node. A test host turns it off, so that a test never starts the user's Node.</summary>
  public bool UseNode { get; init; } = true;

  /// <summary>What reads a meal, or null for Minnex.Node. A test host gives a stub of <c>food.recognize</c>.</summary>
  public IMealReader? MealReader { get; init; }

  /// <summary>Where the engine keeps its secrets, or null for the OS credential store.</summary>
  public ICredentialStore? CredentialStore { get; init; }

  /// <summary>Optional multi-Node compute pool override; production uses <see cref="NodeLink"/> when <see cref="UseNode"/> is true.</summary>
  public INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional pack manager override for first-run setup and Settings -&gt; AI &amp; models tests.</summary>
  public IPackManager? PackManager { get; init; }

  /// <summary>Optional network &amp; devices backend override for isolated pairing, discovery, and multi-Node tests.</summary>
  public INetworkDevicesBackend? NetworkDevicesBackend { get; init; }

  /// <summary>Optional external inference engine manager override for isolated Settings -&gt; AI &amp; models tests.</summary>
  public IInferenceEngineManager? InferenceEngines { get; init; }
}
