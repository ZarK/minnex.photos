namespace Minnex.Photos.Sidecar;

/// <summary>
/// What copy detection knows about one file copy, all from the file copy's own active revision. A missing
/// value says nothing: it neither suggests nor refuses a pair.
/// </summary>
public sealed record CopyEvidence
{
  public required string FileCopyId { get; init; }

  /// <summary>The complete content hash (SHA-256, any fixed text form); files with equal hashes are one photo.</summary>
  public string? ContentHash { get; init; }

  /// <summary>The 64-bit dHash of the thumbnail stage.</summary>
  public long? Dhash { get; init; }

  /// <summary>
  /// The dHashes of the same picture turned a quarter, a half and three quarters (<see cref="TurnedDhashes"/>), so
  /// the dHash index finds a copy that was turned.
  /// </summary>
  public IReadOnlyList<long>? TurnedDhashes { get; init; }

  /// <summary>The file's own resolved capture time, whatever its source.</summary>
  public CopyMoment? Time { get; init; }

  public CopyCounters Counters { get; init; } = CopyCounters.None;

  public ExposureValues Exposure { get; init; } = ExposureValues.None;

  /// <summary>The file's read faces and the shape of its picture; null when faces were not read.</summary>
  public FaceWitness? Faces { get; init; }

  /// <summary>Width × height after orientation; 0 when unknown.</summary>
  public long PixelArea { get; init; }
}

/// <summary>
/// A file copy's own capture time to the second, as text in the form <c>yyyy-MM-ddTHH:mm:ss</c>, and the
/// sub-second digits the file wrote (all zeros included). <see cref="IsWeak"/> marks a time that is only a date or
/// a guess: a stand-in, or a time from a file name, a folder or the file's own date.
/// </summary>
public sealed record CopyMoment(string Second, string? SubsecondDigits, bool IsWeak)
{
  /// <summary>The calendar day, the date part of the text.</summary>
  public string Day => Second.Length >= 10 ? Second[..10] : Second;
}

/// <summary>
/// The frame and shutter counters a camera writes, and Apple's content identifier, as the file holds them.
/// </summary>
public sealed record CopyCounters(string? CameraModel, string? ImageNumber, string? FileNumber, string? ShutterCount, string? ContentIdentifier)
{
  public static readonly CopyCounters None = new(null, null, null, null, null);
}

/// <summary>The aperture (f-number), shutter time as the camera wrote it, and ISO.</summary>
public sealed record ExposureValues(double? FNumber, string? ShutterTime, double? Iso)
{
  public static readonly ExposureValues None = new(null, null, null);
}

/// <summary>
/// The faces of a file copy that have a reading, with the aspect ratio (width ÷ height) of the picture the boxes
/// are fractions of.
/// </summary>
public sealed record FaceWitness(double AspectRatio, IReadOnlyList<WitnessFace> Faces);

/// <summary>A read face: its box centre as fractions of the picture's width and height, and its reading.</summary>
public readonly record struct WitnessFace(double CentreX, double CentreY, ExpressionReading Expression);

