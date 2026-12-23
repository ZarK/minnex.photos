using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Validates fingerprint write payloads against product storage invariants before persistence.
/// </summary>
public static class FingerprintWriteValidation
{
  public static void Validate(FingerprintWrite write)
  {
    if (write.BytesHashed < 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_bytes_hashed", "bytes_hashed must be non-negative.");
    }

    // Open-error / failed items must not be persisted as fingerprint success-shaped records.
    // Hash computation callers omit the write entirely when a file cannot be opened.
    if (write.HashStatus == FingerprintHashStatus.Failed)
    {
      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "fingerprint_open_error_not_stored",
              "Open-error fingerprints must not be stored. Omit the fingerprint write when a file cannot be opened.");
    }

    if (write.HashStatus is not (FingerprintHashStatus.Complete or FingerprintHashStatus.Partial))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_hash_status", $"Unsupported hash status '{write.HashStatus}'.");
    }

    FingerprintHashCodec.ValidateContentHashBlob(write.ContentHash);
    FingerprintHashCodec.ValidateContentHashHex(write.ContentHashHex);
  }
}
