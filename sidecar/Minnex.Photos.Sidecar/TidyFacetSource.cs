using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The Tidy filter dimension (engine contract 3.5 <c>tidy</c>; 10-tidy-mode 3.16), grouped: Needs
/// a hand (the same items as the Where and When rooms), Maybe leave out (the piles of 3.15), Place
/// came from and Time came from (exactly one row each per item), and Files.
/// </summary>
internal sealed class TidyFacetSource : IFacetSource
{
  public const string Key = "tidy";
  public const string SocialGroupId = "tidy:out:social";
  public const string SocialOtherId = "tidy:out:social:other";
  private const int ChunkSize = 5_000;

  public static readonly (string Slug, string Label)[] KnownSocialApps =
  {
    ("whatsapp", "WhatsApp"),
    ("snapchat", "Snapchat"),
    ("instagram", "Instagram"),
    ("messenger", "Messenger"),
    ("facebook", "Facebook"),
    ("telegram", "Telegram"),
    ("signal", "Signal"),
    ("discord", "Discord"),
    ("tiktok", "TikTok"),
  };

  private static readonly HashSet<string> KnownSocialSlugs = KnownSocialApps.Select(entry => entry.Slug).ToHashSet(StringComparer.Ordinal);

  private static readonly (string Group, string Label, (string Leaf, string Label)[] Leaves)[] Tree =
  {
    ("needs", "Needs a hand", new[] { ("no_place", "No place yet"), ("only_date", "Only the date"), ("file_date", "Date from the file") }),
    ("out", "Clutter", new[]
    {
      ("screenshots", "Screenshots"),
      ("documents", "Receipts, documents, and slides"),
      ("social", "Social media and saved images"),
      ("blurred", "Blurry repeats"),
      ("smaller", "Smaller duplicate files"),
      ("mixed", "Stay through one copy"),
      ("returned", "Came back"),
    }),
    ("place", "Place came from", new[]
    {
      ("you", "You"), ("camera", "The camera's GPS"), ("route", "A workout route"), ("copy", "A copy of the photo"),
      ("timeline", "Your location history"), ("visit", "The visit timeline"), ("nearby", "A photo minutes apart"),
      ("coarse_timeline", "Your location history, roughly"), ("name_only", "A place name only"), ("nowhere", "Nowhere yet"),
    }),
    ("time", "Time came from", new[]
    {
      ("none", "No date"), ("copy", "A copy of the photo"), ("you", "You"), ("only_date", "Only the date"),
      ("file_name", "The file name"), ("file_date", "The file's date"), ("recorded", "Recorded with the photo"),
    }),
    ("files", "Files", new[] { ("one", "One file"), ("several", "Several files"), ("formats", "Several formats"), ("aside", "With a file set aside") }),
  };

  private static readonly HashSet<string> DocumentTypes = new(StringComparer.Ordinal) { "receipt", "document", "slide", "whiteboard", "handwriting", "code", "chart" };

  private readonly TidyLibrary library;

  public TidyFacetSource(ITidyEvidence? evidence = null)
  {
    library = new TidyLibrary(evidence);
  }

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(Key, "Tidy", "Tidy", FacetDimensionKind.Grouped, FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued),
  };

  public static string NodeId(string group, string leaf) => $"{Key}:{group}:{leaf}";

  /// <summary>Lowercase ASCII slug for a social app name; returns <c>other</c> when empty.</summary>
  public static string SocialAppSlug(string? app)
  {
    if (string.IsNullOrWhiteSpace(app))
    {
      return "other";
    }

    var chars = new List<char>(app.Length);
    var prevSep = false;
    foreach (var ch in app.Trim())
    {
      if (char.IsAsciiLetterOrDigit(ch))
      {
        chars.Add(char.ToLowerInvariant(ch));
        prevSep = false;
      }
      else if (!prevSep && chars.Count > 0)
      {
        chars.Add('_');
        prevSep = true;
      }
    }

    while (chars.Count > 0 && chars[^1] == '_')
    {
      chars.RemoveAt(chars.Count - 1);
    }

    return chars.Count == 0 ? "other" : new string(chars.ToArray());
  }

  public static string SocialAppNodeId(string? app)
  {
    var slug = SocialAppSlug(app);
    return slug == "other" ? SocialOtherId : $"{SocialGroupId}:{slug}";
  }

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    long order = 0;
    foreach (var (group, label, leaves) in Tree)
    {
      var groupId = $"{Key}:{group}";
      batch.UpsertNode(Key, new FacetNodeSpec(groupId, label, Order: order++));
      foreach (var (leaf, leafLabel) in leaves)
      {
        var leafId = NodeId(group, leaf);
        batch.UpsertNode(Key, new FacetNodeSpec(leafId, leafLabel, groupId, order++));
        if (leafId == SocialGroupId)
        {
          foreach (var (slug, appLabel) in KnownSocialApps)
          {
            batch.UpsertNode(Key, new FacetNodeSpec($"{SocialGroupId}:{slug}", appLabel, SocialGroupId, order++));
          }

          batch.UpsertNode(Key, new FacetNodeSpec(SocialOtherId, "Other saved images", SocialGroupId, order++));
        }
      }
    }

    var extraSocialSlugs = new HashSet<string>(StringComparer.Ordinal);
    foreach (var chunk in items.Chunk(ChunkSize))
    {
      cancellationToken.ThrowIfCancellationRequested();
      var tidy = library.Of(connection, chunk.Select(item => item.MinnexItemId).ToArray(), cancellationToken)
          .ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
      var piles = Piles(connection, tidy.Values.ToArray(), cancellationToken);
      var ids = JsonSerializer.Serialize(chunk.Select(item => item.MinnexItemId));
      var mixed = FolderRules.MixedAmong(connection, ids);
      var returned = FolderRules.ReturnedAmong(connection, ids);
      foreach (var item in chunk)
      {
        if (tidy.TryGetValue(item.MinnexItemId, out var tidyItem)
            && !tidyItem.Veiled && !tidyItem.LeftOut
            && tidyItem.OriginKind == "social"
            && !string.IsNullOrWhiteSpace(tidyItem.OriginApp))
        {
          var slug = SocialAppSlug(tidyItem.OriginApp);
          if (slug != "other" && !KnownSocialSlugs.Contains(slug) && extraSocialSlugs.Add(slug))
          {
            batch.UpsertNode(Key, new FacetNodeSpec($"{SocialGroupId}:{slug}", tidyItem.OriginApp.Trim(), SocialGroupId, order++));
          }
        }

        var folderLeaves = (mixed.Contains(item.MinnexItemId) ? new[] { NodeId("out", "mixed") } : Array.Empty<string>())
            .Concat(returned.Contains(item.MinnexItemId) ? new[] { NodeId("out", "returned") } : Array.Empty<string>());
        batch.SetLeaves(item.Ordinal, Key, tidyItem is not null ? LeavesOf(tidyItem, piles).Concat(folderLeaves).ToArray() : Array.Empty<string>());
      }
    }
  }

  /// <summary>The leaves of one item: its needs, its clutter piles, where its place and its time came from, and its files.</summary>
  public static IReadOnlyList<string> LeavesOf(TidyItem item, (IReadOnlySet<string> Smaller, IReadOnlySet<string> Blurred) piles)
  {
    var leaves = new List<string>();
    if (item.Unplaced)
    {
      leaves.Add(NodeId("needs", "no_place"));
    }

    if (item.WaitingForTime)
    {
      leaves.Add(NodeId("needs", item.TimeKind == TidyTimeKind.DateOnly ? "only_date" : "file_date"));
    }

    if (!item.Veiled && !item.LeftOut)
    {
      if (item.ContentType == "screenshot" || item.OriginKind == "screenshot")
      {
        leaves.Add(NodeId("out", "screenshots"));
      }
      else if (item.ContentType is { } type && DocumentTypes.Contains(type))
      {
        leaves.Add(NodeId("out", "documents"));
      }
      else if (item.OriginKind == "social")
      {
        leaves.Add(SocialAppNodeId(item.OriginApp));
      }
      else if (item.ContentType is "meme" or "logo")
      {
        leaves.Add(SocialOtherId);
      }

      if (piles.Smaller.Contains(item.MinnexItemId))
      {
        leaves.Add(NodeId("out", "smaller"));
      }

      if (piles.Blurred.Contains(item.MinnexItemId))
      {
        leaves.Add(NodeId("out", "blurred"));
      }
    }

    leaves.Add(NodeId("place", item.PlaceFrom));
    leaves.Add(NodeId("time", item.TimeFrom));
    leaves.Add(NodeId("files", item.FileCopyCount > 1 ? "several" : "one"));
    if (item.FileFormats > 1)
    {
      leaves.Add(NodeId("files", "formats"));
    }

    if (item.FileSetAside)
    {
      leaves.Add(NodeId("files", "aside"));
    }

    return leaves;
  }

  private (IReadOnlySet<string> Smaller, IReadOnlySet<string> Blurred) Piles(SqliteConnection connection, IReadOnlyList<TidyItem> items, CancellationToken cancellationToken)
  {
    if (library.Evidence is not { } evidence)
    {
      return (new HashSet<string>(), new HashSet<string>());
    }

    var candidates = items.Where(item => !item.Veiled && !item.LeftOut).ToArray();
    var lookAlikes = evidence.LookAlikes(connection, candidates.Select(item => item.MinnexItemId).ToArray());
    var known = items.ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
    var missing = lookAlikes.Values.SelectMany(list => list).Select(like => like.MinnexItemId).Where(id => !known.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
    foreach (var other in library.Of(connection, missing, cancellationToken))
    {
      known[other.MinnexItemId] = other;
    }

    var (smaller, blurred) = TidyQueries.CopyPiles(candidates, lookAlikes, known);
    return (smaller.Keys.Select(item => item.MinnexItemId).ToHashSet(StringComparer.Ordinal), blurred.Keys.Select(item => item.MinnexItemId).ToHashSet(StringComparer.Ordinal));
  }
}
