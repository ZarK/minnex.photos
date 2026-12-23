using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A vocabulary concept that can name a theme: its group (scene, subject, activity), id, label, and its text
/// embedding in the image model's space, L2-normalised.
/// </summary>
public sealed record ThemeConcept(string Group, string Id, string Label, float[] Vector);

/// <summary>A theme: its index, its name of one or two concept labels, its size and the concepts that named it.</summary>
public sealed record LibraryTheme(int Index, string Label, int Size, IReadOnlyList<string> ConceptIds);

/// <summary>The theme of each row (-1 for a removed row) and the themes that have members.</summary>
public sealed record LibraryThemeResult(int[] ThemeOf, IReadOnlyList<LibraryTheme> Themes);

/// <summary>
/// Themes of a library: spherical k-means over the image embeddings (the rows re-normalised as floats), K = 24, 30
/// iterations, the starting centres K distinct rows drawn with seed 7. A theme is named by the concept whose mean
/// similarity over its members exceeds the library's by the most (its lift) and has not named an earlier theme, plus
/// a second concept of another group when its lift is at least 0.8 of the first's (among the next three).
/// Themes change when the library changes; ids are theme indices of one run.
/// </summary>
public static class EmbeddingThemes
{
  public const int DefaultCount = 24;
  public const int DefaultIterations = 30;
  public const int DefaultSeed = 7;
  public const double SecondNameShare = 0.8;
  private const int RowBlock = 4096;

  public static LibraryThemeResult Find(
          Int8EmbeddingSet set,
          IReadOnlyList<ThemeConcept> concepts,
          IReadOnlySet<int>? removed = null,
          int count = DefaultCount,
          int iterations = DefaultIterations,
          int seed = DefaultSeed)
  {
    ArgumentNullException.ThrowIfNull(set);
    ArgumentNullException.ThrowIfNull(concepts);
    var dimensions = set.Dimensions;
    if (concepts.Any(concept => concept.Vector.Length != dimensions))
    {
      throw new ArgumentException($"Concept vectors must have {dimensions} values.", nameof(concepts));
    }

    var rows = Enumerable.Range(0, set.Count).Where(row => removed is null || !removed.Contains(row)).ToArray();
    var themeOf = Enumerable.Repeat(-1, set.Count).ToArray();
    if (rows.Length == 0)
    {
      return new LibraryThemeResult(themeOf, Array.Empty<LibraryTheme>());
    }

    var k = Math.Min(count, rows.Length);
    var random = new Random(seed);
    var centres = new float[k][];
    var starts = new HashSet<int>();
    while (starts.Count < k)
    {
      starts.Add(rows[random.Next(rows.Length)]);
    }

    var index = 0;
    foreach (var start in starts.Order())
    {
      centres[index++] = Normalized(set, start);
    }

    var assignment = new int[rows.Length];
    for (var iteration = 0; iteration < iterations; iteration++)
    {
      Assign(set, rows, centres, assignment);
      var (sums, sizes) = Sums(set, rows, assignment, k);
      for (var theme = 0; theme < k; theme++)
      {
        // A centre that lost every member keeps its place.
        if (sizes[theme] > 0)
        {
          centres[theme] = Normalize(sums[theme]);
        }
      }
    }

    Assign(set, rows, centres, assignment);
    var (themeSums, themeSizes) = Sums(set, rows, assignment, k);
    for (var position = 0; position < rows.Length; position++)
    {
      themeOf[rows[position]] = assignment[position];
    }

    var library = new float[dimensions];
    foreach (var sum in themeSums)
    {
      TensorPrimitives.Add(library, sum, library);
    }

    TensorPrimitives.Multiply(library, 1f / rows.Length, library);
    var libraryLift = concepts.Select(concept => TensorPrimitives.Dot(concept.Vector, library)).ToArray();
    var themes = new List<LibraryTheme>();
    var used = new HashSet<string>(StringComparer.Ordinal);
    for (var theme = 0; theme < k; theme++)
    {
      if (themeSizes[theme] == 0)
      {
        continue;
      }

      var mean = new float[dimensions];
      TensorPrimitives.Multiply(themeSums[theme], 1f / themeSizes[theme], mean);
      var lift = concepts.Select((concept, position) => TensorPrimitives.Dot(concept.Vector, mean) - libraryLift[position]).ToArray();
      var order = Enumerable.Range(0, concepts.Count)
              .OrderByDescending(position => lift[position])
              .ThenBy(position => position)
              .Where(position => !used.Contains(concepts[position].Id))
              .ToArray();
      if (order.Length == 0)
      {
        continue;
      }

      var first = order[0];
      var names = new List<int> { first };
      foreach (var next in order.Skip(1).Take(3))
      {
        if (lift[next] >= SecondNameShare * lift[first] && concepts[next].Group != concepts[first].Group)
        {
          names.Add(next);
          break;
        }
      }

      used.Add(concepts[first].Id);
      themes.Add(new LibraryTheme(
              theme,
              string.Join(" and ", names.Select(position => concepts[position].Label)),
              themeSizes[theme],
              names.Select(position => concepts[position].Id).ToArray()));
    }

    return new LibraryThemeResult(themeOf, themes);
  }

  private static void Assign(Int8EmbeddingSet set, int[] rows, float[][] centres, int[] assignment)
  {
    Parallel.For(0, (rows.Length + RowBlock - 1) / RowBlock, block =>
    {
      var vector = new float[set.Dimensions];
      var end = Math.Min(rows.Length, (block + 1) * RowBlock);
      for (var position = block * RowBlock; position < end; position++)
      {
        Load(set, rows[position], vector);
        var best = 0;
        var bestDot = float.NegativeInfinity;
        for (var theme = 0; theme < centres.Length; theme++)
        {
          var dot = TensorPrimitives.Dot(vector, centres[theme]);
          if (dot > bestDot)
          {
            best = theme;
            bestDot = dot;
          }
        }

        assignment[position] = best;
      }
    });
  }

  /// <summary>Per theme, the sum of its members' normalised rows, added in row order for the same result every run.</summary>
  private static (float[][] Sums, int[] Sizes) Sums(Int8EmbeddingSet set, int[] rows, int[] assignment, int k)
  {
    var blocks = (rows.Length + RowBlock - 1) / RowBlock;
    var partial = new float[blocks][][];
    var partialSizes = new int[blocks][];
    Parallel.For(0, blocks, block =>
    {
      var sums = Enumerable.Range(0, k).Select(_ => new float[set.Dimensions]).ToArray();
      var sizes = new int[k];
      var vector = new float[set.Dimensions];
      var end = Math.Min(rows.Length, (block + 1) * RowBlock);
      for (var position = block * RowBlock; position < end; position++)
      {
        Load(set, rows[position], vector);
        TensorPrimitives.Add(sums[assignment[position]], vector, sums[assignment[position]]);
        sizes[assignment[position]]++;
      }

      partial[block] = sums;
      partialSizes[block] = sizes;
    });

    var total = Enumerable.Range(0, k).Select(_ => new float[set.Dimensions]).ToArray();
    var totalSizes = new int[k];
    for (var block = 0; block < blocks; block++)
    {
      for (var theme = 0; theme < k; theme++)
      {
        TensorPrimitives.Add(total[theme], partial[block][theme], total[theme]);
        totalSizes[theme] += partialSizes[block][theme];
      }
    }

    return (total, totalSizes);
  }

  private static void Load(Int8EmbeddingSet set, int row, float[] vector)
  {
    var values = set.Row(row);
    var inverse = set.InverseNorm(row);
    for (var index = 0; index < values.Length; index++)
    {
      vector[index] = values[index] * inverse;
    }
  }

  private static float[] Normalized(Int8EmbeddingSet set, int row)
  {
    var vector = new float[set.Dimensions];
    Load(set, row, vector);
    return vector;
  }

  private static float[] Normalize(float[] vector)
  {
    var norm = TensorPrimitives.Norm(vector);
    var result = new float[vector.Length];
    TensorPrimitives.Multiply(vector, 1f / norm, result);
    return result;
  }
}
