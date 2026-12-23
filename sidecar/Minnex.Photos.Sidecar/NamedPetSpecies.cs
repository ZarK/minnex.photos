using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A current detected animal face as the species of a named pet reads it: its box and its detected species.</summary>
internal readonly record struct DetectedAnimalFace(float CentreX, float CentreY, float Width, float Height, string Species);

/// <summary>
/// The species of the pets named in files. While only the engine has set the species of a pet, it is the species of
/// most of the detected animal faces its name regions cover; on a tie, or with no such face, the species stays. Each
/// change is one engine change set in the pet's history, so undo reverses it, and a species set, removed or undone by
/// hand is never set again.
/// </summary>
internal static class NamedPetSpecies
{
  /// <summary>
  /// Sets the species of each pet whose name regions cover detected animal faces mostly of another species.
  /// <paramref name="animalFaces"/> gives the current animal faces of the minnex items asked for, by minnex item id.
  /// </summary>
  public static void Update(
      SqliteConnection connection,
      IntentService intent,
      IReadOnlyDictionary<string, EmbeddedItemNames> embedded,
      Func<IReadOnlySet<string>, IReadOnlyDictionary<string, List<DetectedAnimalFace>>> animalFaces)
  {
    var persons = PeopleInputs.ReadPersons(connection);
    if (!persons.Values.Any(person => person.IsPet && person.Exists))
    {
      return;
    }

    var byName = EmbeddedPersonNames.PersonsByName(connection, persons);
    var regions = new List<(string PetId, string ItemId, FaceBox Box)>();
    var free = new Dictionary<string, bool>(StringComparer.Ordinal);
    foreach (var (itemId, names) in embedded)
    {
      foreach (var region in names.Regions)
      {
        if (region.Name is { } regionName
            && region.Box is { Width: > 0, Height: > 0 } box
            && byName.TryGetValue(EmbeddedPersonNames.Key(regionName), out var named)
            && PeopleInputs.Resolve(persons, named) is { } petId
            && persons[petId] is { IsPet: true, Exists: true }
            && (free.TryGetValue(petId, out var known) ? known : free[petId] = SetOnlyByEngine(connection, petId)))
        {
          regions.Add((petId, itemId, box));
        }
      }
    }

    if (regions.Count == 0)
    {
      return;
    }

    var faces = animalFaces(regions.Select(region => region.ItemId).ToHashSet(StringComparer.Ordinal));
    var counts = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
    foreach (var (petId, itemId, box) in regions)
    {
      if (CoveredSpecies(faces.GetValueOrDefault(itemId), box) is { } species)
      {
        var tally = counts.TryGetValue(petId, out var found) ? found : counts[petId] = new Dictionary<string, int>(StringComparer.Ordinal);
        tally[species] = tally.GetValueOrDefault(species) + 1;
      }
    }

    foreach (var (petId, tally) in counts)
    {
      if (Majority(tally) is { } species && species != persons[petId].Species)
      {
        intent.Execute(new IntentCommandRequest(
            "people.update",
            [petId],
            JsonSerializer.SerializeToElement(new { species }),
            IntentSurface.Engine,
            Origin: IntentActor.Engine));
      }
    }
  }

  /// <summary>The species most of the faces are of; null on a tie or without faces.</summary>
  public static string? Majority(IReadOnlyDictionary<string, int> tally)
  {
    string? best = null;
    var most = 0;
    var tied = false;
    foreach (var (species, count) in tally)
    {
      if (count > most)
      {
        (best, most, tied) = (species, count, false);
      }
      else if (count == most)
      {
        tied = true;
      }
    }

    return tied ? null : best;
  }

  /// <summary>The detected species of the face a region covers best above the overlap a region names a face from, or null.</summary>
  private static string? CoveredSpecies(IReadOnlyList<DetectedAnimalFace>? faces, FaceBox box)
  {
    var best = FaceOwnership.RegionMatchOverlap;
    string? species = null;
    foreach (var face in faces ?? [])
    {
      var overlap = FaceOwnership.IntersectionOverUnion(
          face.CentreX, face.CentreY, face.Width, face.Height,
          (float)box.CenterX, (float)box.CenterY, (float)box.Width, (float)box.Height);
      if (overlap > best)
      {
        best = overlap;
        species = face.Species;
      }
    }

    return species;
  }

  /// <summary>Whether every change of the pet's species came from the engine and none of them was undone; true with no change.</summary>
  private static bool SetOnlyByEngine(SqliteConnection connection, string petId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (
          SELECT 1 FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id
          WHERE c.target_kind = 'person' AND c.target_id = $pet AND c.field = 'species'
            AND (s.origin <> 'engine' OR EXISTS (SELECT 1 FROM intent_change_sets AS back WHERE back.reverts_change_set_id = s.id)));
        """;
    command.Parameters.AddWithValue("$pet", petId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0;
  }
}
