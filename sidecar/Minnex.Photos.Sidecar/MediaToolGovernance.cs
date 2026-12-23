using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

public sealed record FfmpegBuildValidationResult(
    bool IsCompliant,
    string? FailureReason,
    IReadOnlyList<string> ForbiddenFlags);

/// <summary>
/// Enforces LGPL-only build compliance for bundled FFmpeg binaries.
/// Any binary reporting --enable-gpl, --enable-nonfree, or a GPL-only license
/// banner is rejected loudly; empty or unparseable output never passes.
/// </summary>
public static partial class FfmpegBuildGuard
{
  private static readonly HashSet<string> ForbiddenFlags = new(StringComparer.OrdinalIgnoreCase)
  {
    "--enable-gpl",
    "--enable-nonfree",
  };

  public static FfmpegBuildValidationResult ValidateBuildConfiguration(string? buildConfOutput, string? licenseOutput = null)
  {
    if (string.IsNullOrWhiteSpace(buildConfOutput))
    {
      return new(false, "ffmpeg -buildconf produced empty output; cannot verify LGPL-only build compliance.", Array.Empty<string>());
    }

    if (!buildConfOutput.Contains("configuration:", StringComparison.OrdinalIgnoreCase))
    {
      return new(false, "ffmpeg -buildconf output did not contain a configuration block; cannot verify LGPL-only build compliance.", Array.Empty<string>());
    }

    var foundForbidden = FlagRegex()
        .Matches(buildConfOutput)
        .Select(match => match.Value.ToLowerInvariant())
        .Where(flag => ForbiddenFlags.Contains(flag))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    if (foundForbidden.Length > 0)
    {
      return new(
          false,
          $"FFmpeg build reports forbidden license flag(s): {string.Join(", ", foundForbidden)}. Bundled FFmpeg must be built strictly as LGPL without GPL or nonfree components.",
          foundForbidden);
    }

    if (!string.IsNullOrWhiteSpace(licenseOutput))
    {
      var hasGpl = licenseOutput.Contains("GNU General Public License", StringComparison.OrdinalIgnoreCase);
      var hasLgpl = licenseOutput.Contains("GNU Lesser General Public License", StringComparison.OrdinalIgnoreCase);
      if (hasGpl && !hasLgpl)
      {
        return new(
            false,
            "FFmpeg license output reports GNU General Public License (GPL) instead of LGPL.",
            new[] { "--enable-gpl" });
      }

      if (NonfreeWordRegex().IsMatch(licenseOutput) && !NotNonfreeRegex().IsMatch(licenseOutput))
      {
        return new(
            false,
            "FFmpeg license output reports a nonfree build.",
            new[] { "--enable-nonfree" });
      }
    }

    return new(true, null, Array.Empty<string>());
  }

  [GeneratedRegex(@"--[a-z0-9][a-z0-9-]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex FlagRegex();

  [GeneratedRegex(@"\bnonfree\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex NonfreeWordRegex();

  [GeneratedRegex(@"\bnot\s+nonfree\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex NotNonfreeRegex();
}
