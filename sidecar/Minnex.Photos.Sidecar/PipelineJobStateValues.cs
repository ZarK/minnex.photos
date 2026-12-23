namespace Minnex.Photos.Sidecar;

internal static class PipelineJobStateValues
{
  public static bool IsTerminal(string state) => state is "completed" or "completed_with_errors" or "failed" or "cancelled";
}
