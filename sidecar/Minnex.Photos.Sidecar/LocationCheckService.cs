using Tjalve.Minnex.Storage;
using static Tjalve.Minnex.Storage.LocationKind;

namespace Minnex.Photos.Sidecar;

/// <summary>Result of validating a Library location or Model storage folder against cloud-sync, network, and removable rules.</summary>
public sealed record FolderLocationCheck(
    string Key,
    string Path,
    string Kind,
    string? Provider,
    bool HasWarning,
    string? Headline,
    string? Detail,
    string? SourceFolderNote,
    string? PrimaryActionLabel);

/// <summary>Evaluates candidate Library location and Model storage paths with Tjalve.Minnex.Storage.</summary>
public static class LocationCheckService
{
  private static readonly (string Token, string Display)[] SyncFolderMarkers =
  [
    ("onedrive", "OneDrive"),
    ("dropbox", "Dropbox"),
    ("icloud drive", "iCloud Drive"),
    ("mobile documents", "iCloud Drive"),
    ("google drive", "Google Drive"),
    ("googledrive", "Google Drive"),
    ("proton drive", "Proton Drive"),
    ("protondrive", "Proton Drive"),
    ("nextcloud", "Nextcloud"),
    ("syncthing", "Syncthing"),
  ];

  public static bool TryValidateCandidatePath(string? rawPath, out string normalized, out string error)
  {
    normalized = string.Empty;
    error = string.Empty;
    if (string.IsNullOrWhiteSpace(rawPath))
    {
      error = "Folder path is required.";
      return false;
    }

    var trimmed = rawPath.Trim();
    if (trimmed.Contains('\0'))
    {
      error = "Folder path contains an invalid null character.";
      return false;
    }

    var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
    if (segments.Any(segment => segment == ".."))
    {
      error = "Folder path must not contain parent-directory traversal (..).";
      return false;
    }

    var isWindowsDrive = trimmed.Length >= 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/');
    var isUnc = trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal);
    var isPosixRoot = trimmed.StartsWith('/');
    if (!isWindowsDrive && !isUnc && !isPosixRoot && !Path.IsPathFullyQualified(trimmed))
    {
      error = "Folder path must be an absolute path.";
      return false;
    }

    normalized = trimmed.TrimEnd('/', '\\');
    if (normalized.Length == 2 && normalized[1] == ':')
    {
      normalized += Path.DirectorySeparatorChar;
    }

    if (normalized.Length == 0)
    {
      normalized = "/";
    }

    return true;
  }

  public static FolderLocationCheck Evaluate(string key, string candidatePath)
  {
    var normalizedKey = string.Equals(key, "packs", StringComparison.Ordinal) ? "packs" : "data";
    var options = new DescribeLocationOptions
    {
      Platform = MinnexStorage.CurrentPlatform,
      Env = MinnexStorage.CurrentEnvironment(),
      Home = MinnexStorage.CurrentHome(),
    };

    LocationDescription? storageDesc = null;
    try
    {
      if (Path.IsPathFullyQualified(candidatePath))
      {
        storageDesc = MinnexStorage.DescribeLocation(candidatePath, options);
      }
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
    {
      storageDesc = null;
    }

    var kind = storageDesc?.Kind ?? Local;
    var provider = storageDesc?.Provider;
    var root = storageDesc?.Root;

    // Recognize canonical cloud-sync and network share paths even when checking hypothetical folders in scratch tests.
    if (kind == Local)
    {
      if (DetectSyncProvider(candidatePath) is { } detectedSync)
      {
        kind = Sync;
        provider = detectedSync.Provider;
        root = detectedSync.Root;
      }
      else if (IsNetworkSharePath(candidatePath))
      {
        kind = Network;
        root = candidatePath;
      }
      else if (IsRemovableHintPath(candidatePath))
      {
        kind = Removable;
        root = candidatePath;
      }
    }

    if (kind == Local)
    {
      return new FolderLocationCheck(normalizedKey, candidatePath, "local", null, false, null, null, null, null);
    }

    var effectiveLocation = storageDesc is not null && storageDesc.Kind != Local
        ? storageDesc
        : new LocationDescription(
            candidatePath,
            kind,
            provider,
            root,
            kind == Network ? LocationEvidence.Unc : LocationEvidence.Segment);
    var size = kind == LocationKind.Sync && Directory.Exists(candidatePath)
        ? MinnexStorage.CountFolderSize(candidatePath)
        : null;
    var contractWarning = MinnexStorage.LocationWarningText(normalizedKey, candidatePath, effectiveLocation, size);

    if (kind == LocationKind.Sync)
    {
      var client = provider ?? "Cloud sync";
      var headline = $"Cloud-synced folder not recommended ({client})";
      if (normalizedKey == "data")
      {
        var detail = $"Syncing an active SQLite catalog database inside {client} can corrupt your library when files change while Photos is running.";
        var note = "You can still add photo source folders stored on OneDrive, Dropbox, or a NAS in the next step.";
        return new FolderLocationCheck(normalizedKey, candidatePath, "sync", client, true, headline, detail, note, "Use default local folder");
      }

      var packsDetail = $"Models and offline maps can be downloaded again at any time. Storing them inside {client} wastes cloud storage and upload bandwidth.";
      return new FolderLocationCheck(normalizedKey, candidatePath, "sync", client, true, headline, packsDetail, null, "Move to local storage");
    }

    if (kind == LocationKind.Network)
    {
      var headline = "Network share not recommended";
      var detail = normalizedKey == "data"
          ? "Running an active SQLite catalog database on a network share can corrupt the catalog and stops Photos if the share disconnects."
          : "Storing re-downloadable models and maps on a network share slows startup and stops offline loading when the share disconnects.";
      var note = normalizedKey == "data" ? "You can still import photo source folders from a NAS or network share in the next step." : null;
      return new FolderLocationCheck(
          normalizedKey,
          candidatePath,
          "network",
          null,
          true,
          headline,
          detail,
          note,
          normalizedKey == "data" ? "Use default local folder" : "Move to local storage");
    }

    if (kind == LocationKind.Removable)
    {
      var headline = "Removable drive warning";
      var detail = contractWarning ?? "When this drive is disconnected, Photos cannot open the folder until it is reconnected.";
      return new FolderLocationCheck(
          normalizedKey,
          candidatePath,
          "removable",
          null,
          true,
          headline,
          detail,
          null,
          normalizedKey == "data" ? "Use default local folder" : "Move to local storage");
    }

    return new FolderLocationCheck(
        normalizedKey,
        candidatePath,
        "package",
        provider,
        true,
        "App-managed folder not recommended",
        contractWarning ?? "This folder may be cleared when the app updates or uninstalls.",
        null,
        normalizedKey == "data" ? "Use default local folder" : "Move to local storage");
  }

  private static (string Provider, string Root)? DetectSyncProvider(string candidatePath)
  {
    var parts = candidatePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
    for (var i = 0; i < parts.Length; i++)
    {
      var lower = parts[i].ToLowerInvariant();
      foreach (var (token, display) in SyncFolderMarkers)
      {
        if (lower == token || lower.StartsWith($"{token} ", StringComparison.Ordinal) || lower.StartsWith($"{token}-", StringComparison.Ordinal) || lower.Contains($" {token}", StringComparison.Ordinal))
        {
          var root = string.Join(Path.DirectorySeparatorChar, parts.Take(i + 1));
          return (display, root);
        }
      }
    }

    return null;
  }

  private static bool IsNetworkSharePath(string candidatePath) =>
      candidatePath.StartsWith(@"\\", StringComparison.Ordinal)
      || candidatePath.StartsWith("//", StringComparison.Ordinal)
      || candidatePath.StartsWith("/mnt/nas/", StringComparison.OrdinalIgnoreCase)
      || candidatePath.StartsWith("/Volumes/NAS", StringComparison.OrdinalIgnoreCase);

  private static bool IsRemovableHintPath(string candidatePath) =>
      candidatePath.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
      || candidatePath.StartsWith("/run/media/", StringComparison.OrdinalIgnoreCase);
}
