using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A user place that matches a search.</summary>
public sealed record UserPlaceHit(string Id, string Name, string Kind, string? Town, string? Country, string? Address, double Lat, double Lon, double? RadiusMetres);

/// <summary>
/// Searches the user's own places (places people go, areas and spots they named) by the words of
/// their name, town and address, the way the registers are searched: every word must appear; a
/// word that is a whole part scores 3, the start of a part 2, inside a part 1; ties go to the
/// shorter text.
/// </summary>
public static class UserPlaceSearch
{
  public static IReadOnlyList<UserPlaceHit> Search(string databasePath, string? query, int limit)
  {
    var words = AddressRegister.SearchWords(query);
    if (words.Length == 0 || limit <= 0)
    {
      return [];
    }

    var hits = new List<(UserPlaceHit Hit, int Score, int Length)>();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, name, kind, town, country, address, latitude, longitude, radius_m
        FROM user_places
        WHERE state = 'active' AND name IS NOT NULL AND latitude IS NOT NULL AND longitude IS NOT NULL;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var hit = new UserPlaceHit(
          reader.GetString(0),
          reader.GetString(1),
          reader.IsDBNull(2) ? "other" : reader.GetString(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetString(4),
          reader.IsDBNull(5) ? null : reader.GetString(5),
          reader.GetDouble(6),
          reader.GetDouble(7),
          reader.IsDBNull(8) ? null : reader.GetDouble(8));
      var text = string.Join(' ', new[] { hit.Name, hit.Town, hit.Address }.OfType<string>());
      if (Score(words, AddressRegister.SearchWords(text)) is > 0 and var score)
      {
        hits.Add((hit, score, text.Length));
      }
    }

    return hits
        .OrderByDescending(entry => entry.Score)
        .ThenBy(entry => entry.Length)
        .ThenBy(entry => entry.Hit.Name, StringComparer.OrdinalIgnoreCase)
        .Take(limit)
        .Select(entry => entry.Hit)
        .ToArray();
  }

  /// <summary>The sum of each word's best level among the parts; 0 when a word is in no part.</summary>
  internal static int Score(IReadOnlyList<string> words, IReadOnlyList<string> parts)
  {
    var score = 0;
    foreach (var word in words)
    {
      var level = 0;
      foreach (var part in parts)
      {
        level = Math.Max(level, part == word ? 3 : part.StartsWith(word, StringComparison.Ordinal) ? 2 : part.Contains(word, StringComparison.Ordinal) ? 1 : 0);
      }

      if (level == 0)
      {
        return 0;
      }

      score += level;
    }

    return score;
  }
}
